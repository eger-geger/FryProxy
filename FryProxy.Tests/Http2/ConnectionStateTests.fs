module FryProxy.Tests.Http2.ConnectionStateTests

open System
open System.Threading
open FryProxy.Http2
open FryProxy.Http2.Frames
open NUnit.Framework

let private initialWindowSizeCases =
    let tc
        (name: string)
        (value: uint32)
        (initialWindowSize: int)
        (streamWindowSize: int)
        (expected: Result<struct (int * uint32), ErrorCode>)
        =
        TestCaseData(value, initialWindowSize, streamWindowSize).Returns(expected).SetName(name)

    [ tc "unchanged initial window preserves stream credit" 10u 10 17
      <| Ok struct (10, 17u)

      tc "increased initial window adjusts stream credit" 15u 10 17
      <| Ok struct (15, 22u)

      tc "decreased initial window adjusts stream credit" 5u 10 17
      <| Ok struct (5, 12u)

      tc "maximum initial window is accepted" 2147483647u 10 10
      <| Ok struct (Int32.MaxValue, uint32 Int32.MaxValue)

      tc "initial window above maximum is rejected" 2147483648u 10 10
      <| Error ErrorCode.FLOW_CONTROL_ERROR

      tc "stream window overflow is rejected" 11u 10 Int32.MaxValue
      <| Error ErrorCode.FLOW_CONTROL_ERROR

      tc "stream window underflow is rejected" 9u 10 Int32.MinValue
      <| Error ErrorCode.FLOW_CONTROL_ERROR ]

[<TestCaseSource(nameof initialWindowSizeCases)>]
let testUpdateInitialWindowSize (value: uint32) (initialWindowSize: int) (streamWindowSize: int) =
    let stream =
        { HttpStream.Open 1u with OutboundWindow = FlowControlWindow(streamWindowSize) }

    let conn =
        { ConnectionState.Empty with
            InitialWindowSize = initialWindowSize
            ActiveStreams = Map.ofList [ 1u, stream ] }

    match ConnectionState.updateInitialWindowSize value conn with
    | Error code -> Error code
    | Ok updated ->
        let streamCredit =
            updated.ActiveStreams[1u].OutboundWindow.ConsumeAsync(uint32 Int32.MaxValue, CancellationToken.None).Result

        Ok struct (updated.InitialWindowSize, streamCredit)

let private findStreamCases =
    let tc (name: string) (conn: ConnectionState) (id: StreamId) (expected: HttpStream) =
        TestCaseData(conn, id).Returns(expected).SetName(name)

    [ tc "stream at next ID is idle" { ConnectionState.Empty with NextStreamId = 3u } 3u (HttpStream.Idle 3u)

      tc "active stream is returned"
      <| { ConnectionState.Empty with
             NextStreamId = 3u
             ActiveStreams = Map.ofList [ 1u, HttpStream.Open 1u ] }
      <| 1u
      <| HttpStream.Open 1u

      tc "missing prior stream is closed" { ConnectionState.Empty with NextStreamId = 3u } 1u (HttpStream.Closed 1u) ]

[<TestCaseSource(nameof findStreamCases)>]
let testFindStream (conn: ConnectionState) id = ConnectionState.findStream conn id

let private isRefusedCases =
    let tc (name: string) (lastStreamId: StreamId voption) (sid: StreamId) (expected: bool) =
        let conn = { ConnectionState.Empty with LastStreamId = lastStreamId }
        TestCaseData(sid, conn).Returns(expected).SetName(name)

    [ tc "stream is not refused without a GOAWAY limit" ValueNone 5u false
      tc "stream below GOAWAY limit is not refused" (ValueSome 5u) 3u false
      tc "stream equal to GOAWAY limit is not refused" (ValueSome 5u) 5u false
      tc "stream above GOAWAY limit is refused" (ValueSome 5u) 7u true ]

[<TestCaseSource(nameof isRefusedCases)>]
let testIsRefused sid (conn: ConnectionState) = ConnectionState.isRefused sid conn

let private closeLocalStreamCases =
    let tc (name: string) (sid: StreamId) (conn: ConnectionState) (expected: ConnectionState) =
        TestCaseData(sid, conn).Returns(expected).SetName(name)

    [ tc "open stream becomes half-closed local" 1u
      <| { ConnectionState.Empty with
             ActiveStreams = Map.ofList [ 1u, HttpStream.Open 1u ] }
      <| { ConnectionState.Empty with
             ActiveStreams = Map.ofList [ 1u, HttpStream.HalfClosedLocal 1u ] }

      tc "half-closed remote stream is removed" 1u
      <| { ConnectionState.Empty with
             ActiveStreams = Map.ofList [ 1u, HttpStream.HalfClosedRemote 1u ] }
      <| ConnectionState.Empty

      tc "half-closed local stream remains unchanged" 1u
      <| { ConnectionState.Empty with
             ActiveStreams = Map.ofList [ 1u, HttpStream.HalfClosedLocal 1u ] }
      <| { ConnectionState.Empty with
             ActiveStreams = Map.ofList [ 1u, HttpStream.HalfClosedLocal 1u ] }

      tc "missing stream leaves state unchanged" 1u ConnectionState.Empty ConnectionState.Empty ]

[<TestCaseSource(nameof closeLocalStreamCases)>]
let testCloseLocalStream sid (conn: ConnectionState) =
    ConnectionState.closeLocalStream sid conn

let private incrementInboundWindowCases =
    let tc (name: string) (sid: StreamId) (size: uint32) (conn: ConnectionState) (expected: ConnectionState) =
        TestCaseData(sid, size, conn).Returns(expected).SetName(name)

    [ tc "active stream increments connection and stream windows" 1u 100u
      <| { ConnectionState.Empty with
             InboundWindow = 10
             ActiveStreams = Map.ofList [ 1u, { HttpStream.Open 1u with InboundWindow = 5 } ] }
      <| { ConnectionState.Empty with
             InboundWindow = 110
             ActiveStreams = Map.ofList [ 1u, { HttpStream.Open 1u with InboundWindow = 105 } ] }

      tc "half-closed local stream increments both windows" 1u 25u
      <| { ConnectionState.Empty with
             InboundWindow = 10
             ActiveStreams = Map.ofList [ 1u, { HttpStream.HalfClosedLocal 1u with InboundWindow = 5 } ] }
      <| { ConnectionState.Empty with
             InboundWindow = 35
             ActiveStreams = Map.ofList [ 1u, { HttpStream.HalfClosedLocal 1u with InboundWindow = 30 } ] }

      tc "missing stream increments only connection window" 1u 50u
      <| { ConnectionState.Empty with InboundWindow = 10 }
      <| { ConnectionState.Empty with InboundWindow = 60 }

      tc "stream zero increments only connection window" 0u 50u
      <| { ConnectionState.Empty with
             InboundWindow = 10
             ActiveStreams = Map.ofList [ 1u, { HttpStream.Open 1u with InboundWindow = 5 } ] }
      <| { ConnectionState.Empty with
             InboundWindow = 60
             ActiveStreams = Map.ofList [ 1u, { HttpStream.Open 1u with InboundWindow = 5 } ] }

      tc "active stream windows saturate at maximum" 1u 2u
      <| { ConnectionState.Empty with
             InboundWindow = Int32.MaxValue - 1
             ActiveStreams = Map.ofList [ 1u, { HttpStream.Open 1u with InboundWindow = Int32.MaxValue - 1 } ] }
      <| { ConnectionState.Empty with
             InboundWindow = Int32.MaxValue
             ActiveStreams = Map.ofList [ 1u, { HttpStream.Open 1u with InboundWindow = Int32.MaxValue } ] }

      tc "large increment saturates connection and stream windows" 1u UInt32.MaxValue
      <| { ConnectionState.Empty with
             InboundWindow = 10
             ActiveStreams = Map.ofList [ 1u, { HttpStream.Open 1u with InboundWindow = 5 } ] }
      <| { ConnectionState.Empty with
             InboundWindow = Int32.MaxValue
             ActiveStreams = Map.ofList [ 1u, { HttpStream.Open 1u with InboundWindow = Int32.MaxValue } ] }

      tc "zero increment leaves state unchanged" 1u 0u
      <| { ConnectionState.Empty with
             InboundWindow = 10
             ActiveStreams = Map.ofList [ 1u, { HttpStream.Open 1u with InboundWindow = 5 } ] }
      <| { ConnectionState.Empty with
             InboundWindow = 10
             ActiveStreams = Map.ofList [ 1u, { HttpStream.Open 1u with InboundWindow = 5 } ] } ]

[<TestCaseSource(nameof incrementInboundWindowCases)>]
let testIncrementInboundWindow sid size (conn: ConnectionState) =
    ConnectionState.incrementInboundWindow sid size conn

let private updateSettingsCases =
    let tc (name: string) (settings: Setting list) (expected: Result<int, ErrorCode>) =
        TestCaseData(settings).Returns(expected).SetName(name)

    [ tc "empty settings preserve state" [] (Ok FlowControl.DefaultWindowSize)

      tc "valid settings that do not change connection state"
      <| [ Setting.headerTableSize 8192u
           Setting.enablePush 0u
           Setting.maxConcurrentStreams 100u
           Setting.maxHeaderListSize 4096u ]
      <| Ok FlowControl.DefaultWindowSize

      tc "ENABLE_PUSH value one is accepted" [ Setting.enablePush 1u ] (Ok FlowControl.DefaultWindowSize)

      tc "INITIAL_WINDOW_SIZE zero is accepted" [ Setting.initialWindowSize 0u ] (Ok 0)

      tc "INITIAL_WINDOW_SIZE updates state" [ Setting.initialWindowSize 32768u ] (Ok 32768)

      tc "INITIAL_WINDOW_SIZE maximum is accepted"
      <| [ Setting.initialWindowSize (uint32 Int32.MaxValue) ]
      <| Ok Int32.MaxValue

      tc "INITIAL_WINDOW_SIZE above maximum is rejected"
      <| [ Setting.initialWindowSize (uint32 (Int32.MaxValue + 1)) ]
      <| Error ErrorCode.FLOW_CONTROL_ERROR

      tc "multiple INITIAL_WINDOW_SIZE settings are applied in order"
      <| [ Setting.initialWindowSize 32768u; Setting.initialWindowSize 16384u ]
      <| Ok 16384

      tc "ENABLE_PUSH value above one is rejected" [ Setting.enablePush 2u ] (Error ErrorCode.PROTOCOL_ERROR)

      tc "MAX_FRAME_SIZE below minimum is rejected" [ Setting.maxFrameSize 16383u ]
      <| Error ErrorCode.PROTOCOL_ERROR

      tc "MAX_FRAME_SIZE minimum is accepted" [ Setting.maxFrameSize 16384u ] (Ok FlowControl.DefaultWindowSize)

      tc "MAX_FRAME_SIZE maximum is accepted" [ Setting.maxFrameSize 16777215u ] (Ok FlowControl.DefaultWindowSize)

      tc "MAX_FRAME_SIZE above maximum is rejected" [ Setting.maxFrameSize 16777216u ]
      <| Error ErrorCode.PROTOCOL_ERROR ]

[<TestCaseSource(nameof updateSettingsCases)>]
let testUpdateSettings (settings: Setting list) =
    ConnectionState.updateSettings settings ConnectionState.Empty
    |> Result.map _.InitialWindowSize
