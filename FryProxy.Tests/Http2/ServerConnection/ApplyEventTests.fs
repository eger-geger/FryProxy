module FryProxy.Tests.Http2.ServerConnection.ApplyEventTests

open System
open FryProxy.Http2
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

let private applyEventCases =
    let tc (name: string) (conn: ConnectionState) (event: ConnectionEvent) (expected: ConnectionState) =
        TestCaseData(conn, event).Returns(expected).SetName(name)

    [ tc "StreamClosed transitions open stream to half-closed local"
      <| connection 10 [ 5 ]
      <| StreamClosed 1u
      <| { connection 10 [ 5 ] with
             ActiveStreams = Map.ofList [ 1u, { HttpStream.HalfClosedLocal 1u with InboundWindow = 5 } ] }

      tc "StreamClosed removes a half-closed remote stream"
      <| { connection 10 [ 5 ] with
             ActiveStreams = Map.ofList [ 1u, { HttpStream.HalfClosedRemote 1u with InboundWindow = 5 } ] }
      <| StreamClosed 1u
      <| { connection 10 [] with NextStreamId = 3u }

      tc "StreamClosed leaves a half-closed local stream unchanged"
      <| { connection 10 [ 5 ] with
             ActiveStreams = Map.ofList [ 1u, { HttpStream.HalfClosedLocal 1u with InboundWindow = 5 } ] }
      <| StreamClosed 1u
      <| { connection 10 [ 5 ] with
             ActiveStreams = Map.ofList [ 1u, { HttpStream.HalfClosedLocal 1u with InboundWindow = 5 } ] }

      tc "StreamClosed on a missing stream leaves state unchanged"
      <| connection 10 [ 5 ]
      <| StreamClosed 3u
      <| connection 10 [ 5 ]

      tc "WindowUpdated increments connection and active stream windows"
      <| connection 10 [ 5 ]
      <| WindowUpdated(1u, 12u)
      <| connection 22 [ 17 ]

      tc "WindowUpdated on stream zero increments only the connection window"
      <| connection 10 [ 5 ]
      <| WindowUpdated(0u, 12u)
      <| connection 22 [ 5 ]

      tc "WindowUpdated on missing stream increments only connection window"
      <| { connection 10 [] with NextStreamId = 3u }
      <| WindowUpdated(1u, 12u)
      <| { connection 22 [] with NextStreamId = 3u }

      tc "WindowUpdated with zero increment leaves state unchanged"
      <| connection 10 [ 5 ]
      <| WindowUpdated(1u, 0u)
      <| connection 10 [ 5 ]

      tc "WindowUpdated saturates connection and stream windows"
      <| connection (Int32.MaxValue - 1) [ Int32.MaxValue - 1 ]
      <| WindowUpdated(1u, 2u)
      <| connection Int32.MaxValue [ Int32.MaxValue ] ]

[<TestCaseSource(nameof applyEventCases)>]
let testApplyEvent (conn: ConnectionState) (event: ConnectionEvent) = ServerConnection.applyEvent conn event
