namespace FryProxy.Http2

open System
open System.Buffers

open FryProxy.Lib
open FryProxy.Extension
open FryProxy.Http2
open FryProxy.Http2.Hpack
open FryProxy.Http2.Frames
open FryProxy.Http2.FrameFlags
open FryProxy.IO


[<Struct>]
type TransitionResult =
    | None
    | ConnectionError of Code: ErrorCode
    | StreamError of StreamId: StreamId * Code: ErrorCode * Data: Octets
    | StreamClosed of StreamId: StreamId
    | PingRequest of Bytes: byte ReadOnlyMemory
    | MessageBody of Stream: HttpStream * Data: Octets
    | DiscardBody of Data: Octets
    | HeaderFields of Stream: HttpStream * Fields: FieldPack List
    | TrailerFields of Stream: HttpStream * Fields: FieldPack List
    | ConnectionClose of Code: ErrorCode
    | SettingsAck
    | ClientSettings of Settings: Setting List

type ConnectionStateTransition = (struct (ConnectionState * TransitionResult))

module Transition =
    let inline connectionError code conn : ConnectionStateTransition = conn, ConnectionError code

    let inline streamError code sid conn : ConnectionStateTransition =
        conn, StreamError(sid, code, EmptyByteSource.Instance)

    let inline streamErrorWithData code sid data conn : ConnectionStateTransition = conn, StreamError(sid, code, data)

    let inline streamRefused sid conn =
        streamError ErrorCode.REFUSED_STREAM sid conn

    let inline ping data cnx : ConnectionStateTransition = cnx, PingRequest data

    let inline close code cnx : ConnectionStateTransition = cnx, ConnectionClose code

    let inline clientSettings settings cnx : ConnectionStateTransition = cnx, ClientSettings settings

    let inline streamClosed sid cnx : ConnectionStateTransition = cnx, StreamClosed sid

    let inline settingsAck cnx : ConnectionStateTransition = cnx, SettingsAck

    let inline content data h2s cnx : ConnectionStateTransition = cnx, MessageBody(h2s, data)

    let inline discard data cnx : ConnectionStateTransition = cnx, DiscardBody(data)

    let inline headerFields h2s fields cnx : ConnectionStateTransition = cnx, HeaderFields(h2s, fields)

    let inline trailerFields h2s fields cnx : ConnectionStateTransition = cnx, TrailerFields(h2s, fields)

    let inline fields kind =
        match kind with
        | Header -> headerFields
        | Trailer -> trailerFields

    let inline pending conn : ConnectionStateTransition = conn, None

module ServerConnection =

    let inline isAdjacentStreams (a: StreamId) (b: StreamId) =
        let d = a - b in d = 2ul || d = 0xfffffffeul

    /// Look up a stream by ID in the connection state.
    let inline private findStream (conn: ConnectionState) id =
        if id >= conn.NextStreamId then
            HttpStream.Idle id
        else
            Map.tryFind id conn.ActiveStreams |> Option.defaultValue (HttpStream.Closed id)

    let inline private isRefused sid conn =
        conn.LastStreamId |> ValueOption.map ((>) sid) |> ValueOption.defaultValue false

    let inline private resetStream errorCode (h2s: HttpStream) conn =
        if h2s.State = StreamState.Closed then
            Transition.pending conn
        else
            { conn with ActiveStreams = conn.ActiveStreams.Remove h2s.Id }
            |> Transition.streamError errorCode h2s.Id

    let inline private resetStreamWithData errorCode (h2s: HttpStream) data conn =
        if h2s.State = StreamState.Closed then
            Transition.discard data conn
        else
            { conn with ActiveStreams = conn.ActiveStreams.Remove h2s.Id }
            |> Transition.streamErrorWithData errorCode h2s.Id data

    let decodeFieldsFrame
        (kind: FieldKind)
        (fh: FrameHeader)
        body
        (h2s: HttpStream)
        (conn: ConnectionState)
        : ConnectionStateTransition =
        let fieldBuff =
            conn.PendingFields
            |> ValueOption.map _.Buffer
            |> ValueOption.defaultValue SizedBuffer.Empty
            |> MemoryPool.Shared.Append
            <| body

        if FrameHeader.hasFlag END_HEADERS fh then
            match Table.decodeFields conn.HPackTable fieldBuff.Span with
            | Ok(fields, table) ->
                let decodedFields = List.map FieldPack.field fields

                let budget =
                    match kind with
                    | Trailer -> h2s.RemainingContent
                    | Header ->
                        match decodedFields |> List.tryFindV (fun f -> f.Name = "content-length") with
                        | ValueNone -> ValueNone
                        | ValueSome { Value = size } ->
                            match UInt64.TryParse size with
                            | true, l -> ValueSome l
                            | _ -> ValueNone

                let validation =
                    match kind with
                    | FieldKind.Header -> Request.requestHeaderFields decodedFields |> Result.map ignore
                    | FieldKind.Trailer -> Validate.trailerFields decodedFields |> Result.map ignore

                match validation with
                | Ok() ->
                    let h2s' = { h2s with RemainingContent = budget }
                    let conn' = { conn with HPackTable = table; PendingFields = ValueNone }

                    match HttpStream.closeRemote fh h2s' with
                    | Ok str -> conn' |> ConnectionState.updateStream str |> Transition.fields kind str fields
                    | Error code -> resetStream code h2s' conn'
                | Error _ -> resetStream ErrorCode.PROTOCOL_ERROR h2s conn
            | Error _ -> Transition.connectionError ErrorCode.COMPRESSION_ERROR conn
        else
            conn
            |> ConnectionState.withPendingFields kind h2s.Id fieldBuff
            |> Transition.pending

    let closeLocalStream sid (conn: ConnectionState) =
        match Map.tryFind sid conn.ActiveStreams with
        | Some h2s when h2s.State = Open ->
            let h2s' = { h2s with State = HalfClosedLocal }
            { conn with ActiveStreams = Map.add sid h2s' conn.ActiveStreams }
        | Some h2s when h2s.State = HalfClosedRemote -> { conn with ActiveStreams = Map.remove sid conn.ActiveStreams }
        | _ -> conn

    let (|ResettableState|_|) state =
        match state with
        | Open
        | Closed
        | Reserved
        | HalfClosedRemote
        | HalfClosedLocal -> true
        | _ -> false

    let inline acknowledgeSettings (body: SettingsBody) =
        if List.isEmpty body.Settings then
            Transition.settingsAck
        else
            Transition.connectionError ErrorCode.FRAME_SIZE_ERROR

    /// Validate and update the initial window size per RFC 9113 §6.9.2.
    ///
    /// Returns ``Error FLOW_CONTROL_ERROR`` if the new value exceeds the maximum
    /// flow-control window size (2^31-1).
    let inline private updateInitialWindowSize (value: uint32) (conn: ConnectionState) =
        if value > FlowControl.MaxWindowSize then
            Error ErrorCode.FLOW_CONTROL_ERROR
        else
            let delta = int32 value - conn.InitialWindowSize

            let accepted =
                conn.ActiveStreams
                |> Map.forall (fun _ h2s -> h2s.OutboundWindow.TryUpdateSize delta)

            if accepted then
                Ok { conn with InitialWindowSize = int value }
            else
                Error ErrorCode.FLOW_CONTROL_ERROR

    [<TailCall>]
    let rec private updateSettingLoop (settings: Setting list) (conn: ConnectionState) =
        match settings with
        | [] -> Ok conn
        | s :: tail ->
            let res =
                match s.Type with
                | SettingType.INITIAL_WINDOW_SIZE -> updateInitialWindowSize s.Value conn
                | SettingType.ENABLE_PUSH when s.Value > 1u -> Error ErrorCode.PROTOCOL_ERROR
                | SettingType.MAX_FRAME_SIZE when s.Value < FrameSize.Min -> Error ErrorCode.PROTOCOL_ERROR
                | SettingType.MAX_FRAME_SIZE when s.Value > FrameSize.Max -> Error ErrorCode.PROTOCOL_ERROR
                | _ -> Ok conn

            match res with
            | Ok conn' -> updateSettingLoop tail conn'
            | err -> err

    let inline private updateSettings settings conn =
        match updateSettingLoop settings conn with
        | Ok conn' -> Transition.clientSettings settings conn'
        | Error code -> Transition.connectionError code conn

    let inline private updateConnectionWindow increment conn =
        if increment = 0u then
            Transition.connectionError ErrorCode.PROTOCOL_ERROR conn
        else if not (conn.OutboundWindow.TryIncrement increment) then
            Transition.connectionError ErrorCode.FLOW_CONTROL_ERROR conn
        else
            Transition.pending conn

    let inline private updateStreamWindow (h2s: HttpStream) increment conn =
        if isRefused h2s.Id conn then
            Transition.pending conn
        elif increment = 0u then
            resetStream ErrorCode.PROTOCOL_ERROR h2s conn
        else if not (h2s.OutboundWindow.TryIncrement increment) then
            resetStream ErrorCode.FLOW_CONTROL_ERROR h2s conn
        else
            Transition.pending conn

    let inline private closeStream (h2s: HttpStream) (conn: ConnectionState) =
        if h2s.State = StreamState.Closed then
            Transition.pending conn
        else
            { conn with ActiveStreams = conn.ActiveStreams.Remove h2s.Id }
            |> Transition.streamClosed h2s.Id

    let inline private openStream (fh: FrameHeader) (hb: HeadersBody) (conn: ConnectionState) =
        let conn' =
            { conn with
                NextStreamId = fh.StreamId + 2u
                OpenedStreams = RangeList.add isAdjacentStreams conn.OpenedStreams fh.StreamId }

        if FrameHeader.hasFlag HeadersFlags.PRIORITY fh && fh.StreamId = hb.Dependency then
            conn' |> Transition.streamError ErrorCode.PROTOCOL_ERROR fh.StreamId
        else
            let state =
                if FrameHeader.hasFlag HeadersFlags.END_STREAM fh then
                    HalfClosedRemote
                else
                    Open

            let h2s =
                { State = state
                  Id = fh.StreamId
                  RemainingContent = ValueNone
                  InboundWindow = FlowControl.DefaultWindowSize
                  OutboundWindow = FlowControlWindow(conn.InitialWindowSize) }

            conn'
            |> ConnectionState.updateStream h2s
            |> decodeFieldsFrame Header fh hb.FieldFragment h2s

    let inline private acceptData (h2s: HttpStream) (fh: FrameHeader) (body: DataBody) (conn: ConnectionState) =
        let streamTransition =
            HttpStream.consumeInboundWindow fh.Length h2s
            |> Result.bind (HttpStream.consumeContentWindow body.Data.Size)
            |> Result.bind (HttpStream.closeRemote fh)

        match streamTransition with
        | Ok h2s' -> conn |> ConnectionState.updateStream h2s' |> Transition.content body.Data h2s'
        | Error code -> resetStreamWithData code h2s body.Data conn

    let inline private validatePriority (fh: FrameHeader) (pb: PriorityBody) conn =
        if pb.Dependency = fh.StreamId then
            Transition.streamError ErrorCode.PROTOCOL_ERROR fh.StreamId conn
        else
            Transition.pending conn

    let inline private protocolError conn =
        Transition.connectionError ErrorCode.PROTOCOL_ERROR conn

    /// HTTP/2 connection state machine: process an incoming frame and produce a state transition.
    ///
    /// Takes the current connection state and a parsed frame, then returns the updated state
    /// along with a TransitionResult indicating any side effects (errors, messages, etc.).
    let transition (conn: ConnectionState) (frame: Frame) =
        let sid = frame.Header.StreamId
        let str = findStream conn sid

        match struct (conn.PendingFields, str.State, frame.Body) with
        | ValueNone, _, GoAway _ when sid <> 0u -> protocolError conn
        | ValueNone, _, GoAway body when body.ErrorCode = ErrorCode.NO_ERROR ->
            { conn with LastStreamId = ValueSome body.Last } |> Transition.pending
        | ValueNone, _, GoAway body -> Transition.close body.ErrorCode conn
        | ValueNone, _, Ping _ when frame.Header.Length <> 8u ->
            Transition.connectionError ErrorCode.FRAME_SIZE_ERROR conn
        | ValueNone, _, Ping _ when sid <> 0u -> protocolError conn
        | ValueNone, _, Ping _ when FrameHeader.hasFlag PingFlags.ACK frame.Header -> Transition.pending conn
        | ValueNone, _, Ping body -> Transition.ping body.Data conn
        | ValueNone, _, Settings _ when sid <> 0u -> protocolError conn
        | ValueNone, _, Settings body when Frame.hasFlag SettingsFlags.ACK frame -> acknowledgeSettings body conn
        | ValueNone, _, Settings body -> updateSettings body.Settings conn
        | ValueNone, _, PushPromise _ -> protocolError conn
        | ValueNone, _, WindowUpdate body when sid = 0u -> updateConnectionWindow body.Increment conn
        | ValueNone, _, Extension body -> Transition.discard body.ExtensionData conn
        // All connection-scoped frames has been processed
        | _, _, _ when sid % 2u = 0u -> protocolError conn
        | ValueNone, _, Data _ when int64 frame.Header.Length > int64 conn.InboundWindow ->
            Transition.connectionError ErrorCode.FLOW_CONTROL_ERROR conn
        | ValueNone, Closed, Data body when RangeList.contains conn.OpenedStreams sid ->
            ConnectionState.consumeInboundWindow frame.Header.Length conn
            |> Transition.streamErrorWithData ErrorCode.STREAM_CLOSED sid body.Data
        | ValueNone, (Idle | Open | HalfClosedLocal), Data body when isRefused sid conn ->
            ConnectionState.consumeInboundWindow frame.Header.Length conn
            |> Transition.discard body.Data
        | ValueNone, (Open | HalfClosedLocal), Data body ->
            ConnectionState.consumeInboundWindow frame.Header.Length conn
            |> acceptData str frame.Header body
        | ValueNone, HalfClosedRemote, Data body ->
            ConnectionState.consumeInboundWindow frame.Header.Length conn
            |> resetStreamWithData ErrorCode.STREAM_CLOSED str body.Data
        | ValueNone, _, Priority pb -> validatePriority frame.Header pb conn
        | ValueNone, _, Continuation _ -> protocolError conn
        | ValueNone, ResettableState, Reset _ -> closeStream str conn
        | ValueNone, Closed, WindowUpdate _ -> Transition.pending conn
        | ValueNone, Closed, _ when RangeList.contains conn.OpenedStreams sid ->
            Transition.connectionError ErrorCode.STREAM_CLOSED conn
        | ValueNone, (Idle | Open), Headers _ when isRefused sid conn -> Transition.streamRefused sid conn //TODO: update HPACK table
        | ValueNone, Idle, Headers body -> openStream frame.Header body conn
        | ValueNone, (Open | HalfClosedLocal), Headers body when Frame.hasFlag HeadersFlags.END_STREAM frame -> // trailers
            match HttpStream.closeRemote frame.Header str with
            | Error code -> resetStream code str conn
            | Ok str' ->
                conn
                |> ConnectionState.updateStream str'
                |> decodeFieldsFrame Trailer frame.Header body.FieldFragment str'
        | ValueNone, (Open | HalfClosedLocal), Headers _ -> resetStream ErrorCode.PROTOCOL_ERROR str conn
        | ValueNone, (Open | HalfClosedRemote | HalfClosedLocal), WindowUpdate body ->
            updateStreamWindow str body.Increment conn
        | ValueNone, HalfClosedRemote, _ -> resetStream ErrorCode.STREAM_CLOSED str conn
        | ValueNone, HalfClosedLocal, _ -> resetStream ErrorCode.STREAM_CLOSED str conn
        | ValueSome ph, (Open | HalfClosedRemote | HalfClosedLocal | Closed), Continuation body when ph.StreamId = sid ->
            decodeFieldsFrame ph.Kind frame.Header body.FieldFragment str conn
        | _ -> protocolError conn
