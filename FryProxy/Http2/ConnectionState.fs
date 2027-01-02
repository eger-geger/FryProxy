namespace FryProxy.Http2

open System

open FryProxy.Extension
open FryProxy.Lib
open FryProxy.Http2.Hpack
open FryProxy.Http2.Frames


/// Incomplete header or trailer data transmitted on a given stream.
[<Struct; CustomEquality; NoComparison>]
type PendingFields =
    internal
        { StreamId: StreamId
          Buffer: byte SizedBuffer
          Kind: FieldKind }

    interface PendingFields IEquatable with
        member this.Equals(other: PendingFields) =
            this.Kind = other.Kind
            && this.StreamId = other.StreamId
            && this.Buffer.Size = other.Buffer.Size
            && this.Buffer.Span.SequenceEqual(other.Buffer.Span)


/// Represents a connection to a single HTTP/2 client.
[<Struct; CustomEquality; NoComparison>]
type ConnectionState =
    internal
        {
            /// Lowest possible identifier for the next active stream.
            /// Incremented by 2 after each new stream is opened to enforce stream multiplexing ordering.
            NextStreamId: StreamId
            /// Identifier of the last stream to be processed before shutting down the connection.
            /// Set when a GOAWAY frame is received; streams with IDs greater than this are refused.
            LastStreamId: StreamId voption
            /// Active streams keyed by stream ID.
            /// Contains streams in states other than IDLE and CLOSED.
            ActiveStreams: Map<StreamId, HttpStream>
            /// Sorted, disjoint intervals of stream IDs that have ever been opened on this connection.
            /// Used to distinguish never-opened streams (PROTOCOL_ERROR) from closed streams (STREAM_CLOSED)
            OpenedStreams: StreamId range list
            /// HPack dynamic table state for header compression and decompression.
            HPackTable: DynamicTable
            /// Incomplete header or trailer fields awaiting a CONTINUATION frame.
            PendingFields: PendingFields voption
            /// Connection-level flow control window governing the total DATA bytes accepted across all streams.
            OutboundWindow: FlowControlWindow
            /// The remaining connection-level flow-control credit granted to the remote endpoint.
            InboundWindow: int
            /// Initial flow control window size for newly opened streams.
            /// Updated via <see cref="SettingType.INITIAL_WINDOW_SIZE"/> SETTINGS frames.
            /// When changed, the delta is applied to all existing active streams per RFC 9113 §6.9.2.
            InitialWindowSize: int
        }

    interface ConnectionState IEquatable with
        member this.Equals(other: ConnectionState) =
            this.NextStreamId = other.NextStreamId
            && this.LastStreamId = other.LastStreamId
            && this.InboundWindow = other.InboundWindow
            && this.ActiveStreams = other.ActiveStreams
            && this.OpenedStreams = other.OpenedStreams
            && this.HPackTable = other.HPackTable
            && this.PendingFields = other.PendingFields
            && this.InitialWindowSize = other.InitialWindowSize


module ConnectionState =

    let Empty =
        { NextStreamId = 1u
          LastStreamId = ValueNone
          ActiveStreams = Map.empty
          OpenedStreams = List.empty
          PendingFields = ValueNone
          HPackTable = Table.empty
          OutboundWindow = FlowControlWindow.Default
          InboundWindow = FlowControl.DefaultWindowSize
          InitialWindowSize = FlowControl.DefaultWindowSize }

    let inline internal withPendingFields kind streamId buffer (conn: ConnectionState) =
        { conn with
            PendingFields = ValueSome { StreamId = streamId; Buffer = buffer; Kind = kind } }

    let inline internal withPendingHeader streamId buffer =
        withPendingFields Header streamId buffer

    let inline internal withPendingTrailer streamId buffer =
        withPendingFields Trailer streamId buffer

    let inline internal updateStream (h2s: HttpStream) (conn: ConnectionState) =
        if h2s.State = Closed then
            { conn with ActiveStreams = conn.ActiveStreams |> Map.remove h2s.Id }
        else
            { conn with ActiveStreams = conn.ActiveStreams |> Map.add h2s.Id h2s }

    /// Applies a local end-of-stream to an active stream, closing it when both sides have ended.
    let inline internal closeLocalStream sid (conn: ConnectionState) =
        match Map.tryFindValue sid conn.ActiveStreams with
        | ValueSome s when s.State = Open ->
            let stream = { s with State = HalfClosedLocal }
            { conn with ActiveStreams = Map.add sid stream conn.ActiveStreams }
        | ValueSome s when s.State = HalfClosedRemote ->
            { conn with ActiveStreams = Map.remove sid conn.ActiveStreams }
        | _ -> conn

    let inline internal consumeInboundWindow size (conn: ConnectionState) =
        { conn with InboundWindow = conn.InboundWindow - int size }

    /// Increments the connection inbound flow-control window and, when active, the given stream's window.
    let inline internal incrementInboundWindow (sid: StreamId) (size: uint32) (conn: ConnectionState) =
        if size = 0u then
            conn
        else
            let activeStreams =
                if sid = 0u then
                    conn.ActiveStreams
                else
                    match Map.tryFindValue sid conn.ActiveStreams with
                    | ValueSome s -> Map.add sid (HttpStream.incrementInboundWindow size s) conn.ActiveStreams
                    | ValueNone -> conn.ActiveStreams

            { conn with
                InboundWindow = FlowControl.creditInboundWindow size conn.InboundWindow
                ActiveStreams = activeStreams }

    /// Looks up a stream by ID, returning its implicit IDLE or CLOSED state when absent.
    let inline internal findStream (conn: ConnectionState) (id: StreamId) =
        if id >= conn.NextStreamId then
            HttpStream.Idle id
        else
            conn.ActiveStreams
            |> Map.tryFindValue id
            |> ValueOption.defaultValue (HttpStream.Closed id)

    /// Returns whether a stream ID exceeds the connection's GOAWAY last-stream ID.
    let inline internal isRefused (sid: StreamId) (conn: ConnectionState) =
        conn.LastStreamId |> ValueOption.map ((>) sid) |> ValueOption.defaultValue false

    /// Validate and update the initial window size per RFC 9113 §6.9.2.
    ///
    /// Returns ``Error FLOW_CONTROL_ERROR`` if the new value exceeds the maximum
    /// flow-control window size (2^31-1).
    let inline internal updateInitialWindowSize (value: uint32) (conn: ConnectionState) =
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

    /// Validates and applies peer SETTINGS values in order per RFC 9113 §6.5.2.
    ///
    /// Updates the initial stream window size and existing stream windows when needed.
    /// Returns the updated connection state, or the connection error for the first invalid setting.
    [<TailCall>]
    let rec internal updateSettings (settings: Setting list) (conn: ConnectionState) =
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
            | Ok conn' -> updateSettings tail conn'
            | err -> err
