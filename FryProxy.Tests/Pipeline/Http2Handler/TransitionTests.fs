module FryProxy.Tests.Pipeline.Http2Handler.TransitionTests

open System
open System.Threading.Channels
open FryProxy.Http2
open FryProxy.Http2.Frames
open FryProxy.IO
open FryProxy.Pipeline.Http2Handler
open FsUnit
open NUnit.Framework

let private connectionEvents events =
    let channel = Channel.CreateUnbounded<ConnectionEvent>()

    for event in events do
        channel.Writer.TryWrite event |> ignore

    channel.Reader

[<Test>]
let ``ignores unsupported frames`` () =
    let state = ConnectionState.Empty
    let transition = transitionConnectionState <| connectionEvents []
    let data = ReadOnlyMemory([| 1uy; 2uy; 3uy; 4uy; 5uy; 6uy; 7uy; 8uy |])

    let extFrame =
        { Header =
            { Length = 0u
              Type = LanguagePrimitives.EnumOfValue<byte, FrameType> 0xFFuy
              Flags = 0uy
              StreamId = 0u }
          Body = Extension { ExtensionData = MemoryByteSource.Empty } }

    transition state extFrame |> should equal
    <| Transition.discard MemoryByteSource.Empty state

    transition state (Frame.ping data) |> should equal <| Transition.ping data state

[<Test>]
let ``closes local and remote streams`` () =
    let transition =
        connectionEvents (List.map StreamClosed [ 1u; 3u; 1u; 9u ])
        |> transitionConnectionState

    let state0 =
        { ConnectionState.Empty with
            NextStreamId = 5u
            ActiveStreams = Map.ofList [ 1u, HttpStream.Open 1u; 3u, HttpStream.Open 3u ]
            OpenedStreams = [ (1u, 3u) ] }

    let state1 =
        { state0 with ActiveStreams = Map.ofList [ 3u, HttpStream.HalfClosedLocal 3u ] }


    transition state0 (Frame.emptyData 1u |> Frame.withFlags DataFlags.END_STREAM)
    |> should equal
    <| Transition.content MemoryByteSource.Empty (HttpStream.Closed 1u) state1

[<Test>]
let ``applies inbound window updates before processing DATA`` () =
    let transition =
        connectionEvents [ WindowUpdated(1u, 5u) ] |> transitionConnectionState

    let payload = MemoryByteSource(ReadOnlyMemory([| 1uy; 2uy; 3uy; 4uy; 5uy |]))

    let state0 =
        { ConnectionState.Empty with
            NextStreamId = 3u
            InboundWindow = 0
            ActiveStreams = Map.ofList [ 1u, { HttpStream.Open 1u with InboundWindow = 0 } ]
            OpenedStreams = [ (1u, 1u) ] }

    let expectedStream = { HttpStream.Open 1u with InboundWindow = 0 }

    let expectedState =
        { state0 with ActiveStreams = Map.ofList [ 1u, expectedStream ] }

    transition state0 (Frame.data 1u payload) |> should equal
    <| Transition.content payload expectedStream expectedState
