namespace FryProxy.Http2

open System
open System.Diagnostics

[<Struct; CustomEquality; NoComparison>]
[<StructuredFormatDisplay("{DisplayText}"); DebuggerDisplay("{DisplayText,nq}")>]
type H2Stream =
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

    /// Creates a new stream in idle state.
    static member Idle sid =
        { Id = sid
          State = Idle
          RemainingContent = ValueNone
          OutboundWindow = FlowControlWindow.Default
          InboundWindow = FlowControl.DefaultWindowSize }

    /// Creates a new stream in closed state.
    static member Closed sid =
        { Id = sid
          State = Closed
          RemainingContent = ValueNone
          OutboundWindow = FlowControlWindow.Empty
          InboundWindow = FlowControl.DefaultWindowSize }

    /// Creates a new stream in open state.
    static member Open sid =
        { Id = sid
          State = Open
          RemainingContent = ValueNone
          OutboundWindow = FlowControlWindow.Default
          InboundWindow = FlowControl.DefaultWindowSize }

    /// Creates a new stream in half-closed state.
    static member HalfClosedRemote sid =
        { Id = sid
          State = HalfClosedRemote
          RemainingContent = ValueNone
          OutboundWindow = FlowControlWindow.Empty
          InboundWindow = FlowControl.DefaultWindowSize }

    /// Creates a new stream in locally half-closed state.
    static member HalfClosedLocal sid =
        { Id = sid
          State = HalfClosedLocal
          RemainingContent = ValueNone
          OutboundWindow = FlowControlWindow.Default
          InboundWindow = FlowControl.DefaultWindowSize }

    member this.DisplayText = $"{{ Id = #{this.Id}; State = {this.State} }}"

    override this.ToString() = this.DisplayText

    interface H2Stream IEquatable with
        member this.Equals(other: H2Stream) : bool =
            this.Id = other.Id
            && this.State = other.State
            && this.InboundWindow = other.InboundWindow
            && this.RemainingContent = other.RemainingContent

    override this.Equals(obj: obj) =
        match obj with
        | :? H2Stream as other -> (this :> H2Stream IEquatable).Equals(other)
        | _ -> false

    override this.GetHashCode() =
        hash (this.Id, this.State, this.InboundWindow, this.RemainingContent)

module H2Stream =

    /// Consumes the specified amount of inbound flow-control credit from the stream.
    /// Returns FLOW_CONTROL_ERROR if the amount exceeds the available window.
    let inline consumeInboundWindow (amount: uint32) (h2s: H2Stream) =
        if int64 amount > int64 h2s.InboundWindow then
            Error ErrorCode.FLOW_CONTROL_ERROR
        else
            Ok { h2s with InboundWindow = h2s.InboundWindow - int amount }

    /// Consumes the specified number of bytes from the stream's remaining content budget.
    /// Returns PROTOCOL_ERROR if the size exceeds the remaining budget; an absent budget is unlimited.
    let inline consumeContentWindow (size: uint64) (h2s: H2Stream) =
        match h2s.RemainingContent with
        | ValueSome budget when budget < size -> Error ErrorCode.PROTOCOL_ERROR
        | ValueSome budget -> Ok { h2s with RemainingContent = ValueSome(budget - size) }
        | ValueNone -> Ok h2s

    /// Applies the remote-side end-of-stream transition and validates the stream's remaining content-length budget.
    /// Returns PROTOCOL_ERROR if the remote side ends the stream while its content-length budget is nonzero.
    let inline closeRemoteStream (fh: FrameHeader) (h2s: H2Stream) : Result<H2Stream, ErrorCode> =
        let isLastFrame =
            h2s.State.IsHalfClosedRemote
            || h2s.State.IsClosed
            || FrameHeader.hasFlag FrameFlags.END_STREAM fh

        let budget = h2s.RemainingContent |> ValueOption.defaultValue 0UL

        if not isLastFrame then
            Ok h2s
        elif budget > 0UL then
            Error ErrorCode.PROTOCOL_ERROR
        elif h2s.State = Closed then
            Ok h2s
        elif h2s.State = HalfClosedLocal then
            Ok { h2s with State = Closed }
        else
            Ok { h2s with State = HalfClosedRemote }
