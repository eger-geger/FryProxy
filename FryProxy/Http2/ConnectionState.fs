namespace FryProxy.Http2

open System

open FryProxy.Extension
open FryProxy.Lib
open FryProxy.Http2.Hpack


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

    let internal withPendingHeader streamId buffer =
        withPendingFields Header streamId buffer

    let internal withPendingTrailer streamId buffer =
        withPendingFields Trailer streamId buffer

    let inline internal updateStream (h2s: HttpStream) (conn: ConnectionState) =
        if h2s.State = Closed then
            { conn with ActiveStreams = conn.ActiveStreams |> Map.remove h2s.Id }
        else
            { conn with ActiveStreams = conn.ActiveStreams |> Map.add h2s.Id h2s }

    let inline internal consumeInboundWindow size (conn: ConnectionState) =
        { conn with InboundWindow = conn.InboundWindow - int size }
