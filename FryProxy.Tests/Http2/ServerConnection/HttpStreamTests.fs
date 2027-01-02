module FryProxy.Tests.Http2.ServerConnection.HttpStreamTests

open System
open FryProxy.Http2
open FsUnit
open NUnit.Framework

let private inboundWindowCases =
    let tc name (amount: uint32) (initialWindow: int) (expected: Result<int, ErrorCode>) =
        TestCaseData(amount, initialWindow, ExpectedResult = expected).SetName(name)

    [ tc "zero amount leaves credit unchanged" 0u 10 (Ok 10)
      tc "amount within credit decreases the window" 4u 10 (Ok 6)
      tc "amount equal to credit exhausts the window" 10u 10 (Ok 0)
      tc "maximum int credit can be consumed" 2147483647u 2147483647 (Ok 0)

      tc "amount above credit is rejected" 11u 10 (Error ErrorCode.FLOW_CONTROL_ERROR)
      tc "nonpositive credit is rejected" 0u -1 (Error ErrorCode.FLOW_CONTROL_ERROR)
      tc "maximum uint amount is rejected without integer overflow" UInt32.MaxValue 0
      <| (Error ErrorCode.FLOW_CONTROL_ERROR) ]

[<TestCaseSource(nameof inboundWindowCases)>]
let ``consumes inbound window credit`` (amount: uint32) (initialWindow: int) =
    HttpStream.consumeInboundWindow amount { HttpStream.Open 1u with InboundWindow = initialWindow }
    |> Result.map _.InboundWindow

let private inboundWindowIncrementCases =
    let tc name (amount: uint32) (initialWindow: int) (expected: int) =
        TestCaseData(amount, initialWindow, ExpectedResult = expected).SetName(name)

    [ tc "zero amount leaves credit unchanged" 0u 10 10
      tc "amount increments credit" 100u 5 105
      tc "increment saturates credit at maximum" 2u (Int32.MaxValue - 1) Int32.MaxValue
      tc "maximum uint increment saturates without integer overflow" UInt32.MaxValue 10 Int32.MaxValue ]

[<TestCaseSource(nameof inboundWindowIncrementCases)>]
let ``increments inbound window credit`` (amount: uint32) (initialWindow: int) =
    HttpStream.incrementInboundWindow amount { HttpStream.Open 1u with InboundWindow = initialWindow }
    |> _.InboundWindow

let private contentWindowCases =
    let tc name (size: uint64) (remaining: uint64 voption) (expected: Result<uint64 voption, ErrorCode>) =
        TestCaseData(size, remaining, ExpectedResult = expected).SetName(name)

    [ tc "unbounded content accepts bytes" 5UL ValueNone (Ok ValueNone)
      tc "partial content consumption reduces budget" 3UL (ValueSome 8UL) (Ok(ValueSome 5UL))
      tc "exact content consumption exhausts budget" 8UL (ValueSome 8UL) (Ok(ValueSome 0UL))
      tc "zero content consumption preserves empty budget" 0UL (ValueSome 0UL) (Ok(ValueSome 0UL))
      tc "content beyond budget is rejected" 9UL (ValueSome 8UL) (Error ErrorCode.PROTOCOL_ERROR) ]

[<TestCaseSource(nameof contentWindowCases)>]
let ``consumes content-length budget`` (size: uint64) (remaining: uint64 voption) =
    HttpStream.consumeContentWindow size { HttpStream.Open 1u with RemainingContent = remaining }
    |> Result.map _.RemainingContent

let private closeRemoteStreamCases =
    let header endStream =
        { Length = 0u
          Type = FrameType.HEADERS
          Flags = if endStream then FrameFlags.END_STREAM else 0uy
          StreamId = 1u }

    let tc name endStream (stream: HttpStream) (expected: Result<HttpStream, ErrorCode>) =
        TestCaseData(header endStream, stream, ExpectedResult = expected).SetName(name)

    let openStream = HttpStream.Open 1u

    [ tc "non-final frame preserves stream and remaining content" false
      <| { openStream with RemainingContent = ValueSome 4UL }
      <| Ok { openStream with RemainingContent = ValueSome 4UL }

      tc "final frame rejects nonzero content budget" true
      <| { openStream with RemainingContent = ValueSome 1UL }
      <| Error ErrorCode.PROTOCOL_ERROR

      tc "final frame with zero content budget half-closes remote side" true
      <| { openStream with RemainingContent = ValueSome 0UL }
      <| Ok { openStream with State = HalfClosedRemote; RemainingContent = ValueSome 0UL }

      tc "final frame without content budget half-closes remote side" true openStream
      <| Ok { openStream with State = HalfClosedRemote }

      tc "final frame closes locally half-closed stream" true (HttpStream.HalfClosedLocal 1u)
      <| Ok { HttpStream.HalfClosedLocal 1u with State = Closed }

      tc "already closed stream remains closed" false (HttpStream.Closed 1u) (Ok(HttpStream.Closed 1u))

      tc "already remote-closed stream rejects remaining content" false
      <| { HttpStream.HalfClosedRemote 1u with RemainingContent = ValueSome 1UL }
      <| Error ErrorCode.PROTOCOL_ERROR ]

[<TestCaseSource(nameof closeRemoteStreamCases)>]
let ``closes remote stream`` (header: FrameHeader) (stream: HttpStream) =
    HttpStream.closeRemote header stream

let private streamEqualityCases =
    let tc name (expected: bool) (left: HttpStream) (right: HttpStream) =
        TestCaseData(expected, left, right).SetName(name)

    let stream = HttpStream.Open 1u

    [ tc "equal stream values have equal hash codes" true stream stream

      tc "different stream ids are unequal" false stream (HttpStream.Open 3u)
      tc "different stream states are unequal" false stream { stream with State = HalfClosedRemote }

      tc "different inbound windows are unequal" false stream
      <| { stream with InboundWindow = stream.InboundWindow - 1 }

      tc "unbounded and zero content budgets are unequal" false stream
      <| { stream with RemainingContent = ValueSome 0UL }

      tc "different content budgets are unequal" false
      <| { stream with RemainingContent = ValueSome 10UL }
      <| { stream with RemainingContent = ValueSome 11UL } ]

[<TestCaseSource(nameof streamEqualityCases)>]
let ``stream equality and hash codes are consistent`` (expected: bool) (left: HttpStream) (right: HttpStream) =
    left.Equals right |> should equal expected
    left.GetHashCode() = right.GetHashCode() |> should equal expected
