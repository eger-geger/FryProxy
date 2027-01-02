module FryProxy.Tests.Http2.ServerConnection.InboundFlowControlTests

open System
open FryProxy.Extension
open FryProxy.Http2
open FryProxy.Http2.Frames
open FryProxy.IO
open FsUnit
open NUnit.Framework

let private connection connectionWindow streamWindows =
    let activeStreams =
        streamWindows
        |> List.mapi (fun i w -> { HttpStream.Open(uint32 (i * 2 + 1)) with InboundWindow = w })
        |> List.map (fun s -> s.Id, s)
        |> Map.ofList

    { ConnectionState.Empty with
        NextStreamId = uint32 (streamWindows.Length * 2 + 1)
        ActiveStreams = activeStreams
        InboundWindow = connectionWindow }

let private octets size : Octets =
    MemoryByteSource(ReadOnlyMemory(Array.create size 0uy))

let private dataFrame sid (data: Octets) padding endStream =
    let frame =
        { Header =
            { Flags = 0uy
              Type = FrameType.DATA
              StreamId = sid
              Length = uint32 data.Size + uint32 padding + (if padding = 0 then 0u else 1u) }
          Body = Data { PadLength = uint8 padding; Data = data } }

    if endStream then
        Frame.withFlags DataFlags.END_STREAM frame
    else
        frame

let private transitionTC name (conn: ConnectionState) (frame: Frame) (expected: ConnectionStateTransition) =
    TestCaseData(conn, frame, ExpectedResult = expected).SetName(name)

let private dataTransitionCases =
    let accepted name connectionCredit streamCredit data padding =
        let s1 =
            { Id = 1u
              State = StreamState.Open
              RemainingContent = ValueNone
              InboundWindow = streamCredit
              OutboundWindow = FlowControlWindow.Default }

        let conn =
            { connection connectionCredit [ streamCredit ] with
                ActiveStreams = Map.ofList [ 1u, s1 ] }

        let frame = dataFrame 1u data padding false
        let charge = int frame.Header.Length

        let s2 = { s1 with InboundWindow = s1.InboundWindow - charge }

        let conn2 =
            { conn with
                InboundWindow = conn.InboundWindow - charge
                ActiveStreams = Map.add 1u s2 conn.ActiveStreams }

        transitionTC name conn frame (struct (conn2, MessageBody(s2, data)))

    let streamError name connectionCredit streamCredit data padding =
        let conn = connection connectionCredit [ streamCredit ]
        let frame = dataFrame 1u data padding false

        let conn2 =
            { conn with
                InboundWindow = conn.InboundWindow - int frame.Header.Length
                ActiveStreams = Map.empty }

        transitionTC name conn frame
        <| struct (conn2, StreamError(1u, ErrorCode.FLOW_CONTROL_ERROR, data))

    let connectionError name connectionCredit streamCredit data padding =
        let conn = connection connectionCredit [ streamCredit ]
        let frame = dataFrame 1u data padding false

        transitionTC name conn frame (struct (conn, ConnectionError ErrorCode.FLOW_CONTROL_ERROR))

    [ accepted "accepts zero DATA with exhausted windows" 0 0 (octets 0) 0
      accepted "accepts DATA at exact shared and stream credit" 7 7 (octets 7) 0
      accepted "accepts padded DATA on an open stream" 10 5 (octets 3) 1

      streamError "stream-window overflow charges the connection window" 100 2 (octets 3) 0
      streamError "padded stream-window overflow charges the connection window" 100 3 (octets 2) 1
      streamError "zero stream window rejects DATA" 100 0 (octets 1) 0
      streamError "negative stream window rejects DATA" 100 -1 (octets 1) 0

      connectionError "connection-window overflow is not committed" 4 5 (octets 5) 0
      connectionError "padded connection-window overflow is not committed" 3 1 (octets 2) 1 ]


let private halfClosedRemoteTransitionCases =
    let data = octets 3
    let frame = dataFrame 1u data 1 false

    let conn1 =
        { connection 5 [ 10 ] with
            ActiveStreams = Map.ofList [ 1u, HttpStream.HalfClosedRemote 1u ] }

    let streamError =
        let conn2 = { conn1 with InboundWindow = 0; ActiveStreams = Map.empty }

        transitionTC "half-closed-remote DATA charges connection credit" conn1 frame
        <| struct (conn2, StreamError(1u, ErrorCode.STREAM_CLOSED, data))


    let connectionError =
        let conn2 = { conn1 with InboundWindow = 4 }

        transitionTC "connection-window overflow on half-closed-remote DATA" conn2 frame
        <| struct (conn2, ConnectionError ErrorCode.FLOW_CONTROL_ERROR)

    [ streamError; connectionError ]


let private finalDataTransitionCases =
    let conn = connection 0 [ 0 ]
    let data = octets 0

    let s2 = { conn.ActiveStreams[1u] with State = StreamState.HalfClosedRemote }
    let conn2 = ConnectionState.updateStream s2 conn

    [ transitionTC "accepts zero-length final DATA with exhausted credit" conn (dataFrame 1u data 0 true)
      <| struct (conn2, MessageBody(s2, data)) ]


let private settingsTransitionCases =
    let conn = connection 25 [ 10 ]
    let settings = [ Setting.initialWindowSize 50u ]

    [ transitionTC "client initial-window setting leaves inbound credit unchanged" conn (Frame.settings settings)
      <| struct ({ conn with InitialWindowSize = 50 }, ClientSettings settings) ]


let private contentLengthTransitionCases =
    let stream =
        { HttpStream.Open 1u with InboundWindow = 10; RemainingContent = ValueSome 1UL }

    let conn1 =
        { ConnectionState.Empty with
            NextStreamId = 3u
            InboundWindow = 10
            ActiveStreams = Map.ofList [ 1u, stream ] }

    let data = octets 2
    let conn2 = { conn1 with InboundWindow = 6; ActiveStreams = Map.empty }

    [ transitionTC "content-length rejection preserves inbound flow-control charge" conn1 (dataFrame 1u data 1 false)
      <| struct (conn2, StreamError(1u, ErrorCode.PROTOCOL_ERROR, data)) ]


let private refusedDataTransitionCases =
    let data = octets 3
    let frame = dataFrame 1u data 1 false

    let conn =
        { ConnectionState.Empty with
            LastStreamId = ValueSome 0u
            InboundWindow = 5 }
    let connWithInsufficientCredit = { conn with InboundWindow = 4 }

    [ transitionTC "refused DATA is discarded and charged" conn frame
      <| struct ({ conn with InboundWindow = 0 }, DiscardBody data)

      transitionTC "connection-window overflow on refused DATA" connWithInsufficientCredit frame
      <| struct (connWithInsufficientCredit, ConnectionError ErrorCode.FLOW_CONTROL_ERROR) ]


let private closedDataTransitionCases =
    let data = octets 3
    let frame = dataFrame 1u data 1 false

    let conn =
        { connection 5 [ 10 ] with
            ActiveStreams = Map.empty
            OpenedStreams = [ 1u, 1u ] }

    let connWithInsufficientCredit = { conn with InboundWindow = 4 }

    [ transitionTC "closed DATA reports STREAM_CLOSED and is charged" conn frame
      <| struct ({ conn with InboundWindow = 0 }, StreamError(1u, ErrorCode.STREAM_CLOSED, data))

      transitionTC "connection-window overflow on closed DATA" connWithInsufficientCredit frame
      <| struct (connWithInsufficientCredit, ConnectionError ErrorCode.FLOW_CONTROL_ERROR) ]


[<TestCaseSource(nameof dataTransitionCases)>]
[<TestCaseSource(nameof settingsTransitionCases)>]
[<TestCaseSource(nameof finalDataTransitionCases)>]
[<TestCaseSource(nameof closedDataTransitionCases)>]
[<TestCaseSource(nameof refusedDataTransitionCases)>]
[<TestCaseSource(nameof contentLengthTransitionCases)>]
[<TestCaseSource(nameof halfClosedRemoteTransitionCases)>]
let testInboundWindowTransition (conn: ConnectionState) (frame: Frame) = ServerConnection.transition conn frame

let private protocolErrorTransitionCases =
    let tcWithStreamId name code conn sid =
        let frame = dataFrame sid (octets 3) 0 false

        transitionTC name conn frame (struct (conn, ConnectionError code))

    let tc name code (conn: ConnectionState) = tcWithStreamId name code conn 1u
    let evenStreamId name code (conn: ConnectionState) = tcWithStreamId name code conn 2u

    [ evenStreamId "even stream ID beats flow control" ErrorCode.PROTOCOL_ERROR (connection 2 [ 2 ])

      tc "pending headers beat flow control" ErrorCode.PROTOCOL_ERROR
      <| (connection 2 [ 2 ] |> ConnectionState.withPendingHeader 1u SizedBuffer.Empty)

      tc "idle stream: protocol error" ErrorCode.PROTOCOL_ERROR
      <| { ConnectionState.Empty with InboundWindow = 5 }

      tc "idle stream: flow-control error" ErrorCode.FLOW_CONTROL_ERROR
      <| { ConnectionState.Empty with InboundWindow = 2 } ]

[<TestCaseSource(nameof protocolErrorTransitionCases)>]
let testProtocolErrorTransition (conn: ConnectionState) (frame: Frame) = ServerConnection.transition conn frame

[<Test>]
let ``connection and stream credit are independent across streams`` () =
    let conn = connection 10 [ 6; 6 ]

    let data1 = octets 4
    let s1 = { conn.ActiveStreams[1u] with InboundWindow = 2 }
    let conn1 = { conn with InboundWindow = 6 } |> ConnectionState.updateStream s1

    ServerConnection.transition conn (dataFrame 1u data1 0 false)
    |> should equal struct (conn1, MessageBody(s1, data1))

    let data2 = octets 3
    let s2 = { conn1.ActiveStreams[3u] with InboundWindow = 3 }
    let conn2 = { conn1 with InboundWindow = 3 } |> ConnectionState.updateStream s2

    ServerConnection.transition conn1 (dataFrame 3u data2 0 false)
    |> should equal struct (conn2, MessageBody(s2, data2))
