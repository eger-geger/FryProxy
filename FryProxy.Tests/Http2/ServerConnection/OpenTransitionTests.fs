module FryProxy.Tests.Http2.ServerConnection.OpenTransitionTests

#nowarn "3391"

open System
open FryProxy.Extension
open FryProxy.IO
open FryProxy.Http
open FryProxy.Http2
open FryProxy.Http2.Frames
open FryProxy.Http2.Hpack
open NUnit.Framework

let zeroTable = { Table.empty with Capacity = 0u }

let openingHeaderBytes, openingTable =
    [ { Name = ":method"; Value = "GET" }
      { Name = ":scheme"; Value = "https" }
      { Name = ":path"; Value = "/" }
      { Name = ":authority"; Value = "example.com" } ]
    |> Table.encodeRawFieldsMem zeroTable

let createOpenCnx () =
    let zeroCnx = { ConnectionState.Empty with HPackTable = zeroTable }

    let cnx =
        Frame.headers 1u openingHeaderBytes
        |> Frame.withFlags HeadersFlags.END_HEADERS
        |> ServerConnection.transition zeroCnx
        |> fstv

    cnx

let transitionTestCases =
    let trailerFields =
        [ { Name = "grpc-status"; Value = "0" }
          { Name = "grpc-message"; Value = "OK" } ]
        |> List.map FieldPack.Default

    let trailerBytes, trailerTable = Table.encodeFieldsMem openingTable trailerFields

    let invalidTrailerFields =
        [ { Name = ":status"; Value = "200" } ] |> List.map FieldPack.NotIndexed

    let invalidTrailerBytes, _ = Table.encodeFieldsMem openingTable invalidTrailerFields

    let openCnx = createOpenCnx ()

    let binaryData = ReadOnlyMemory([| 0uy; 1uy; 2uy; 3uy; 4uy; 5uy; 6uy; 7uy |])

    let dataStream =
        { HttpStream.Open 1u with
            InboundWindow = FlowControl.DefaultWindowSize - binaryData.Length }

    let tc name (frame: Frame) (expected: ConnectionStateTransition) =
        TestCaseData(frame, ExpectedResult = expected).SetName(name)

    [ tc "open another stream with default inbound credit"
      <| Frame.headers 3u ReadOnlyMemory.Empty
      <| ({ openCnx with
              NextStreamId = 5u
              ActiveStreams =
                  openCnx.ActiveStreams
                  |> Map.add 1u (HttpStream.Open 1u)
                  |> Map.add 3u (HttpStream.Open 3u)
              OpenedStreams = [ (1u, 3u) ] }
          |> ConnectionState.withPendingHeader 3u SizedBuffer.Empty
          |> Transition.pending)

      tc "noop priority frame" <| Frame.priority 1u <| Transition.pending openCnx

      tc "complete trailer header frame"
      <| (Frame.headers 1u trailerBytes
          |> Frame.withFlags HeadersFlags.END_STREAM
          |> Frame.withFlags HeadersFlags.END_HEADERS)
      <| (Transition.trailerFields (HttpStream.HalfClosedRemote 1u) trailerFields
          <| { openCnx with
                 HPackTable = trailerTable
                 ActiveStreams = openCnx.ActiveStreams.Add(1u, HttpStream.HalfClosedRemote 1u)
                 PendingFields = ValueNone })

      tc "pseudo-header field in trailers resets stream"
      <| (Frame.headers 1u invalidTrailerBytes
          |> Frame.withFlags HeadersFlags.END_STREAM
          |> Frame.withFlags HeadersFlags.END_HEADERS)
      <| Transition.streamError ErrorCode.PROTOCOL_ERROR 1u { openCnx with ActiveStreams = Map.empty }

      tc "empty trailer header frame"
      <| (Frame.headers 1u ReadOnlyMemory.Empty |> Frame.withFlags HeadersFlags.END_STREAM)
      <| ({ openCnx with
              ActiveStreams = openCnx.ActiveStreams.Add(1u, HttpStream.HalfClosedRemote 1u) }
          |> ConnectionState.withPendingTrailer 1u SizedBuffer.Empty
          |> Transition.pending)

      tc "trailer header frame without end stream"
      <| (Frame.headers 1u trailerBytes |> Frame.withFlags HeadersFlags.END_HEADERS)
      <| Transition.streamError ErrorCode.PROTOCOL_ERROR 1u { openCnx with ActiveStreams = Map.empty }

      tc "data frame"
      <| Frame.binaryData 1u binaryData
      <| Transition.content
          (MemoryByteSource binaryData)
          dataStream
          { openCnx with
              InboundWindow = FlowControl.DefaultWindowSize - binaryData.Length
              ActiveStreams = Map.add 1u dataStream openCnx.ActiveStreams }

      tc "unexpected continuation frame"
      <| Frame.continuation 1u ReadOnlyMemory.Empty
      <| Transition.connectionError ErrorCode.PROTOCOL_ERROR openCnx

      tc "reset stream"
      <| Frame.reset 1u ErrorCode.CANCEL
      <| ({ openCnx with ActiveStreams = Map.empty } |> Transition.streamClosed 1u)

      tc "window update zero increment"
      <| Frame.windowUpdate 1u 0u
      <| Transition.streamError ErrorCode.PROTOCOL_ERROR 1u { openCnx with ActiveStreams = Map.empty }

      tc "window update" <| Frame.windowUpdate 1u 10u <| Transition.pending openCnx

      tc "push promise"
      <| Frame.pushPromise 1u
      <| Transition.connectionError ErrorCode.PROTOCOL_ERROR openCnx ]

[<TestCaseSource(nameof transitionTestCases)>]
let testTransition frame =
    ServerConnection.transition (createOpenCnx ()) frame
