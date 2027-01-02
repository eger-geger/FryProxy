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

[<Struct>]
type ConnectionEvent =
    | StreamClosed of StreamId: StreamId
    | WindowUpdated of StreamId: StreamId * Increment: uint32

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

    let inline streamClosed sid cnx : ConnectionStateTransition = cnx, TransitionResult.StreamClosed sid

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

    let inline acknowledgeSettings (body: SettingsBody) =
        if List.isEmpty body.Settings then
            Transition.settingsAck
        else
            Transition.connectionError ErrorCode.FRAME_SIZE_ERROR

    let inline private updateConnectionWindow increment conn =
        if increment = 0u then
            Transition.connectionError ErrorCode.PROTOCOL_ERROR conn
        else if not (conn.OutboundWindow.TryIncrement increment) then
            Transition.connectionError ErrorCode.FLOW_CONTROL_ERROR conn
        else
            Transition.pending conn

    let inline private updateStreamWindow (h2s: HttpStream) increment conn =
        if ConnectionState.isRefused h2s.Id conn then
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

    let inline private transitionDuringHeaderBlock (pending: PendingFields) (conn: ConnectionState) (frame: Frame) =
        let sid = frame.Header.StreamId
        let str = ConnectionState.findStream conn sid

        match struct (str.State, frame.Body) with
        | (Open | HalfClosedRemote | HalfClosedLocal | Closed), Continuation body when pending.StreamId = sid ->
            decodeFieldsFrame pending.Kind frame.Header body.FieldFragment str conn
        | _ -> protocolError conn

    let inline private transitionOutsideHeaderBlock (conn: ConnectionState) (frame: Frame) =
        let sid = frame.Header.StreamId
        let str = ConnectionState.findStream conn sid

        match struct (str.State, frame.Body) with
        | _, GoAway _ when sid <> 0u -> protocolError conn
        | _, GoAway body when body.ErrorCode = ErrorCode.NO_ERROR ->
            Transition.pending { conn with LastStreamId = ValueSome body.Last }
        | _, GoAway body -> Transition.close body.ErrorCode conn
        | _, Ping _ when frame.Header.Length <> 8u -> Transition.connectionError ErrorCode.FRAME_SIZE_ERROR conn
        | _, Ping _ when sid <> 0u -> protocolError conn
        | _, Ping _ when FrameHeader.hasFlag PingFlags.ACK frame.Header -> Transition.pending conn
        | _, Ping body -> Transition.ping body.Data conn
        | _, Settings _ when sid <> 0u -> protocolError conn
        | _, Settings body when Frame.hasFlag SettingsFlags.ACK frame -> acknowledgeSettings body conn
        | _, Settings body ->
            match ConnectionState.updateSettings body.Settings conn with
            | Ok conn' -> Transition.clientSettings body.Settings conn'
            | Error code -> Transition.connectionError code conn
        | _, PushPromise _ -> protocolError conn
        | _, WindowUpdate body when sid = 0u -> updateConnectionWindow body.Increment conn
        | _, Extension body -> Transition.discard body.ExtensionData conn
        // All connection-scoped frames has been processed
        | _ when sid % 2u = 0u -> protocolError conn
        | _, Continuation _ -> protocolError conn
        | _, Priority pb -> validatePriority frame.Header pb conn
        | _, Data _ when int64 frame.Header.Length > int64 conn.InboundWindow ->
            Transition.connectionError ErrorCode.FLOW_CONTROL_ERROR conn
        | Closed, Data body when RangeList.contains conn.OpenedStreams sid ->
            ConnectionState.consumeInboundWindow frame.Header.Length conn
            |> Transition.streamErrorWithData ErrorCode.STREAM_CLOSED sid body.Data
        | (Idle | Open | HalfClosedLocal), Data body when ConnectionState.isRefused sid conn ->
            ConnectionState.consumeInboundWindow frame.Header.Length conn
            |> Transition.discard body.Data
        | (Open | HalfClosedLocal), Data body ->
            ConnectionState.consumeInboundWindow frame.Header.Length conn
            |> acceptData str frame.Header body
        | HalfClosedRemote, Data body ->
            ConnectionState.consumeInboundWindow frame.Header.Length conn
            |> resetStreamWithData ErrorCode.STREAM_CLOSED str body.Data
        | (Open | Closed | Reserved | HalfClosedRemote | HalfClosedLocal), Reset _ -> closeStream str conn
        | Closed, WindowUpdate _ -> Transition.pending conn
        | Closed, _ when RangeList.contains conn.OpenedStreams sid ->
            Transition.connectionError ErrorCode.STREAM_CLOSED conn
        | (Idle | Open), Headers _ when ConnectionState.isRefused sid conn -> Transition.streamRefused sid conn //TODO: update HPACK table
        | Idle, Headers body -> openStream frame.Header body conn
        | (Open | HalfClosedLocal), Headers body when Frame.hasFlag HeadersFlags.END_STREAM frame -> // trailers
            match HttpStream.closeRemote frame.Header str with
            | Error code -> resetStream code str conn
            | Ok str' ->
                conn
                |> ConnectionState.updateStream str'
                |> decodeFieldsFrame Trailer frame.Header body.FieldFragment str'
        | (Open | HalfClosedLocal), Headers _ -> resetStream ErrorCode.PROTOCOL_ERROR str conn
        | (Open | HalfClosedRemote | HalfClosedLocal), WindowUpdate body -> updateStreamWindow str body.Increment conn
        | (HalfClosedRemote | HalfClosedLocal), _ -> resetStream ErrorCode.STREAM_CLOSED str conn
        | _ -> protocolError conn

    /// HTTP/2 connection state machine: process an incoming frame and produce a state transition.
    ///
    /// Takes the current connection state and a parsed frame, then returns the updated state
    /// along with a TransitionResult indicating any side effects (errors, messages, etc.).
    let transition (conn: ConnectionState) (frame: Frame) =
        match conn.PendingFields with
        | ValueSome pending -> transitionDuringHeaderBlock pending conn frame
        | ValueNone -> transitionOutsideHeaderBlock conn frame

    /// Applies an internal feedback event (such as a locally closed stream or replenished inbound window)
    /// to the connection state.
    let applyEvent (conn: ConnectionState) (event: ConnectionEvent) =
        match event with
        | StreamClosed sid -> ConnectionState.closeLocalStream sid conn
        | WindowUpdated(sid, inc) -> ConnectionState.incrementInboundWindow sid inc conn
