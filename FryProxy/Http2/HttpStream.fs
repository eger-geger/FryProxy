namespace FryProxy.Http2

open System
open System.Diagnostics

[<Struct; CustomEquality; NoComparison>]
[<StructuredFormatDisplay("{DisplayText}"); DebuggerDisplay("{DisplayText,nq}")>]
type HttpStream =
    internal
        {
            /// The identifier of the HTTP/2 stream.
            Id: StreamId
            /// The current state of the stream.
            State: StreamState
            /// The stream's outbound flow-control window.
            OutboundWindow: FlowControlWindow
            /// The remaining flow-control credit granted to the remote endpoint for this stream.
            InboundWindow: int
            /// The number of request-body bytes remaining according to the content-length header, if present.
            RemainingContent: uint64 voption
        }

    member this.DisplayText = $"{{ Id = #{this.Id}; State = {this.State} }}"

    override this.ToString() = this.DisplayText

    interface HttpStream IEquatable with
        member this.Equals(other: HttpStream) : bool =
            this.Id = other.Id
            && this.State = other.State
            && this.InboundWindow = other.InboundWindow
            && this.RemainingContent = other.RemainingContent

    override this.Equals(obj: obj) =
        match obj with
        | :? HttpStream as other -> (this :> HttpStream IEquatable).Equals(other)
        | _ -> false

    override this.GetHashCode() =
        hash (this.Id, this.State, this.InboundWindow, this.RemainingContent)

module HttpStream =

    /// Creates a new stream in idle state.
    let inline Idle sid =
        { Id = sid
          State = Idle
          RemainingContent = ValueNone
          OutboundWindow = FlowControlWindow.Default
          InboundWindow = FlowControl.DefaultWindowSize }

    /// Creates a new stream in closed state.
    let inline Closed sid =
        { Id = sid
          State = Closed
          RemainingContent = ValueNone
          OutboundWindow = FlowControlWindow.Empty
          InboundWindow = FlowControl.DefaultWindowSize }

    /// Creates a new stream in open state.
    let inline Open sid =
        { Id = sid
          State = Open
          RemainingContent = ValueNone
          OutboundWindow = FlowControlWindow.Default
          InboundWindow = FlowControl.DefaultWindowSize }

    /// Creates a new stream in half-closed state.
    let inline HalfClosedRemote sid =
        { Id = sid
          State = HalfClosedRemote
          RemainingContent = ValueNone
          OutboundWindow = FlowControlWindow.Empty
          InboundWindow = FlowControl.DefaultWindowSize }

    /// Creates a new stream in locally half-closed state.
    let inline HalfClosedLocal sid =
        { Id = sid
          State = HalfClosedLocal
          RemainingContent = ValueNone
          OutboundWindow = FlowControlWindow.Default
          InboundWindow = FlowControl.DefaultWindowSize }

    /// Consumes the specified amount of inbound flow-control credit from the stream.
    /// Returns FLOW_CONTROL_ERROR if the amount exceeds the available window.
    let inline consumeInboundWindow (amount: uint32) (h2s: HttpStream) =
        if int64 amount > int64 h2s.InboundWindow then
            Error ErrorCode.FLOW_CONTROL_ERROR
        else
            Ok { h2s with InboundWindow = h2s.InboundWindow - int amount }

    /// Increments the stream's inbound flow-control window by the specified amount.
    let inline incrementInboundWindow (amount: uint32) (h2s: HttpStream) =
        { h2s with InboundWindow = FlowControl.creditInboundWindow amount h2s.InboundWindow }

    /// Consumes the specified number of bytes from the stream's remaining content budget.
    /// Returns PROTOCOL_ERROR if the size exceeds the remaining budget; an absent budget is unlimited.
    let inline consumeContentWindow (size: uint64) (h2s: HttpStream) =
        match h2s.RemainingContent with
        | ValueSome budget when budget < size -> Error ErrorCode.PROTOCOL_ERROR
        | ValueSome budget -> Ok { h2s with RemainingContent = ValueSome(budget - size) }
        | ValueNone -> Ok h2s

    /// Applies the remote-side end-of-stream transition and validates the stream's remaining content-length budget.
    /// Returns PROTOCOL_ERROR if the remote side ends the stream while its content-length budget is nonzero.
    let inline closeRemote (fh: FrameHeader) (s: HttpStream) : Result<HttpStream, ErrorCode> =
        if not (s.State.IsHalfClosedRemote || s.State.IsClosed || FrameHeader.isEndOfStream fh) then
            Ok s
        elif 0UL < ValueOption.defaultValue 0UL s.RemainingContent then
            Error ErrorCode.PROTOCOL_ERROR
        elif s.State = StreamState.Closed then
            Ok s
        elif s.State = StreamState.HalfClosedLocal then
            Ok { s with State = StreamState.Closed }
        else
            Ok { s with State = StreamState.HalfClosedRemote }
