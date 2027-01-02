module FryProxy.Tests.Http2.ServerConnection.PendingFieldsTests

#nowarn "3391"

open System
open FryProxy.Extension
open FryProxy.Http
open FryProxy.Http2
open FryProxy.Http2.Frames
open FryProxy.Http2.Hpack
open FsUnit
open FsUnitTyped
open NUnit.Framework

let zeroTbl = { Table.empty with Capacity = 0u }
let zeroCnx = { ConnectionState.Empty with HPackTable = zeroTbl }

let failedTransitionTestCases =
    let firstFields =
        [ { Name = ":method"; Value = "GET" }
          { Name = ":scheme"; Value = "https" }
          { Name = ":path"; Value = "/resources" }
          { Name = ":authority"; Value = "example.com" }
          { Name = "user-agent"; Value = "Mozilla/5.0 (Windows NT 10.0; Win64; x64)" }
          { Name = "accept"; Value = "application/json, text/plain, */*" } ]
        |> List.map FieldPack.Default

    let secondFields =
        [ { Name = "accept-encoding"; Value = "gzip, deflate, br" }
          { Name = "accept-language"; Value = "en-US,en;q=0.9" }
          { Name = "cache-control"; Value = "no-cache" } ]
        |> List.map FieldPack.Default

    let headers1, table = Table.encodeFieldsMem zeroTbl firstFields
    let headers2, _ = Table.encodeFieldsMem table secondFields

    let firstFrame = Frame.headers 1u headers1

    let tc (name: string) (pendingCnx: ConnectionState) (secondFrame: Frame) (expected: ConnectionStateTransition) =
        TestCaseData(pendingCnx, secondFrame, ExpectedResult = expected).SetName(name)

    let failed name (secondFrame: Frame) =
        let pendingCnx = ServerConnection.transition zeroCnx firstFrame |> fstv

        tc name pendingCnx secondFrame
        <| Transition.connectionError ErrorCode.PROTOCOL_ERROR pendingCnx

    [ failed "HEADERS" <| Frame.headers 1u headers2

      failed "DATA" <| Frame.emptyData 1u

      failed "PRIORITY" <| Frame.priority 1u

      failed "RST_STREAM" <| Frame.reset 1u ErrorCode.NO_ERROR

      failed "SETTINGS" <| Frame.settings List.Empty

      failed "PING" <| Frame.pingDefault ()

      failed "GOAWAY" <| Frame.goAway 1u ErrorCode.NO_ERROR

      failed "WINDOW_UPDATE" <| Frame.windowUpdate 1u 100u

      failed "PUSH_PROMISE" <| Frame.pushPromise 1u

      failed "CONTINUATION with wrong stream id" <| Frame.continuation 3u headers2 ]

[<TestCaseSource(nameof failedTransitionTestCases)>]
let testTransitionFails pendingCnx secondFrame =
    ServerConnection.transition pendingCnx secondFrame

[<Test>]
let testTransitionSucceeds () =
    let alphaFields1 =
        [ { Name = ":method"; Value = "GET" }
          { Name = ":scheme"; Value = "https" }
          { Name = ":path"; Value = "/resources" }
          { Name = ":authority"; Value = "example.com" } ]
        |> List.map FieldPack.Default

    let alphaFields2 =
        [ { Name = "user-agent"; Value = "Mozilla/5.0 (Windows NT 10.0; Win64; x64)" } ]
        |> List.map FieldPack.Default

    let betaFields =
        [ { Name = ":method"; Value = "POST" }
          { Name = ":scheme"; Value = "https" }
          { Name = ":path"; Value = "/api" }
          { Name = ":authority"; Value = "example.com" }
          { Name = "content-type"; Value = "application/json" }
          { Name = "content-length"; Value = "156" }
          { Name = "user-agent"; Value = "Mozilla/5.0 (Windows NT 10.0; Win64; x64)" } ]
        |> List.map FieldPack.Default

    let alphaBytes1, table1 = Table.encodeFieldsMem zeroTbl alphaFields1
    let alphaBytes2, table2 = Table.encodeFieldsMem table1 alphaFields2
    let betaBytes, table3 = Table.encodeFieldsMem table2 betaFields

    let cnx1 =
        { ConnectionState.Empty with
            NextStreamId = 3u
            HPackTable = table1
            ActiveStreams = Map.ofList [ (1u, HttpStream.Open 1u) ]
            OpenedStreams = [ (1u, 1u) ] }
        |> ConnectionState.withPendingHeader 1u (SizedBuffer.From alphaBytes1)

    let cnx2 = { cnx1 with HPackTable = table2; PendingFields = ValueNone }

    let cnx3 =
        { cnx2 with
            NextStreamId = 5u
            ActiveStreams = cnx1.ActiveStreams.Add(3u, HttpStream.Open 3u)
            OpenedStreams = [ (1u, 3u) ] }
        |> ConnectionState.withPendingHeader 3u (SizedBuffer.From betaBytes)

    Frame.headers 1u alphaBytes1
    |> ServerConnection.transition zeroCnx
    |> shouldEqual (Transition.pending cnx1)

    Frame.continuation 1u ReadOnlyMemory.Empty
    |> ServerConnection.transition cnx1
    |> shouldEqual (Transition.pending cnx1)

    Frame.continuation 1u alphaBytes2
    |> Frame.withFlags ContinuationFlags.END_HEADERS
    |> ServerConnection.transition cnx1
    |> shouldEqual (Transition.headerFields (HttpStream.Open 1u) (alphaFields1 @ alphaFields2) cnx2)

    Frame.headers 3u betaBytes
    |> ServerConnection.transition cnx2
    |> shouldEqual (Transition.pending cnx3)

    Frame.continuation 3u ReadOnlyMemory.Empty
    |> Frame.withFlags ContinuationFlags.END_HEADERS
    |> ServerConnection.transition cnx3
    |> shouldEqual (
        let stream3 = { HttpStream.Open 3u with RemainingContent = ValueSome 156UL }

        Transition.headerFields stream3 betaFields
        <| { cnx3 with
               ActiveStreams = Map.add 3u stream3 cnx3.ActiveStreams
               PendingFields = ValueNone
               HPackTable = table3 }
    )

[<Test>]
let testReset () =
    let fields =
        [ { Name = ":method"; Value = "GET" }
          { Name = ":scheme"; Value = "https" }
          { Name = ":path"; Value = "/resources" }
          { Name = ":authority"; Value = "example.com" } ]
        |> List.map FieldPack.Default

    let headerBytes, table = Table.encodeFieldsMem zeroTbl fields

    let cnx1 =
        { ConnectionState.Empty with
            NextStreamId = 3u
            HPackTable = table
            ActiveStreams = Map.ofList [ (1u, HttpStream.Open 1u) ]
            OpenedStreams = [ (1u, 1u) ] }

    let cnx2 =
        { cnx1 with
            NextStreamId = 5u
            ActiveStreams = cnx1.ActiveStreams.Add(3u, HttpStream.Open 3u)
            OpenedStreams = [ (1u, 3u) ] }
        |> ConnectionState.withPendingHeader 3u (SizedBuffer.From headerBytes)

    let cnx3 = { cnx2 with PendingFields = ValueNone; HPackTable = table }
    let cnx4 = { cnx3 with ActiveStreams = cnx3.ActiveStreams.Remove 3u }

    Frame.headers 1u headerBytes
    |> Frame.withFlags ContinuationFlags.END_HEADERS
    |> ServerConnection.transition zeroCnx
    |> shouldEqual (Transition.headerFields (HttpStream.Open 1u) fields cnx1)

    Frame.headers 3u headerBytes
    |> ServerConnection.transition cnx1
    |> shouldEqual (Transition.pending cnx2)

    Frame.reset 1u ErrorCode.CANCEL
    |> ServerConnection.transition cnx2
    |> shouldEqual (Transition.connectionError ErrorCode.PROTOCOL_ERROR cnx2)

    Frame.continuation 3u ReadOnlyMemory.Empty
    |> Frame.withFlags ContinuationFlags.END_HEADERS
    |> ServerConnection.transition cnx2
    |> shouldEqual (Transition.headerFields (HttpStream.Open 3u) fields cnx3)

    Frame.reset 3u ErrorCode.CANCEL
    |> ServerConnection.transition cnx3
    |> shouldEqual (Transition.streamClosed 3u cnx4)

// Test that CONTINUATION frames are accepted on HalfClosed streams (RFC 9113 §5.1)
// This covers the h2spec generic/3.10 fix: CONTINUATION is "effectively part of the HEADERS"
// and must be accepted regardless of whether END_STREAM was set on the initial HEADERS.
[<Test>]
let testContinuationOnHalfClosedStream () =
    let fields1 =
        [ { Name = ":method"; Value = "GET" }
          { Name = ":scheme"; Value = "https" }
          { Name = ":path"; Value = "/resources" }
          { Name = ":authority"; Value = "example.com" } ]
        |> List.map FieldPack.Default

    let fields2 =
        [ { Name = "user-agent"; Value = "Mozilla/5.0" } ] |> List.map FieldPack.Default

    let bytes1, table1 = Table.encodeFieldsMem zeroTbl fields1
    let bytes2, table2 = Table.encodeFieldsMem table1 fields2

    // Simulate a connection where the initial HEADERS had END_STREAM set,
    // transitioning the stream to HalfClosed, but END_HEADERS was not set,
    // so we're waiting for CONTINUATION frames.
    let cnx =
        { zeroCnx with
            NextStreamId = 3u
            ActiveStreams = Map.ofList [ (1u, HttpStream.HalfClosedRemote 1u) ]
            OpenedStreams = [ (1u, 1u) ] }
        |> ConnectionState.withPendingHeader 1u (SizedBuffer.From bytes1)

    let expectedCnx = { cnx with PendingFields = ValueNone; HPackTable = table2 }

    Frame.continuation 1u bytes2
    |> Frame.withFlags ContinuationFlags.END_HEADERS
    |> ServerConnection.transition cnx
    |> shouldEqual (Transition.headerFields (HttpStream.HalfClosedRemote 1u) (fields1 @ fields2) expectedCnx)

[<Test>]
let testLocalEndDuringPendingTrailers () =
    let fields = [ { Name = "grpc-status"; Value = "0" } ] |> List.map FieldPack.Default
    let bytes, table = Table.encodeFieldsMem zeroTbl fields

    let cnx =
        { zeroCnx with
            NextStreamId = 3u
            ActiveStreams = Map.ofList [ 1u, HttpStream.Open 1u ]
            OpenedStreams = [ (1u, 1u) ] }

    let pending =
        Frame.headers 1u bytes
        |> Frame.withFlags HeadersFlags.END_STREAM
        |> ServerConnection.transition cnx
        |> fstv

    let closing = ServerConnection.closeLocalStream 1u pending
    closing.ActiveStreams |> shouldEqual Map.empty

    Frame.continuation 1u ReadOnlyMemory.Empty
    |> Frame.withFlags ContinuationFlags.END_HEADERS
    |> ServerConnection.transition closing
    |> shouldEqual (
        Transition.trailerFields (HttpStream.Closed 1u) fields
        <| { closing with PendingFields = ValueNone; HPackTable = table }
    )

// Test multiple CONTINUATION frames on a HalfClosed stream (h2spec generic/3.10 case 2)
[<Test>]
let testMultipleContinuationsOnHalfClosedStream () =
    let fields1 =
        [ { Name = ":method"; Value = "GET" }
          { Name = ":scheme"; Value = "https" }
          { Name = ":path"; Value = "/resources" }
          { Name = ":authority"; Value = "example.com" } ]
        |> List.map FieldPack.Default

    let fields2 =
        [ { Name = "user-agent"; Value = "Mozilla/5.0" } ] |> List.map FieldPack.Default

    let fields3 =
        [ { Name = "accept"; Value = "text/html" } ] |> List.map FieldPack.Default

    let bytes1, table1 = Table.encodeFieldsMem zeroTbl fields1
    let bytes2, table2 = Table.encodeFieldsMem table1 fields2
    let bytes3, table3 = Table.encodeFieldsMem table2 fields3

    // Stream is HalfClosed (END_STREAM set on initial HEADERS),
    // header block split across HEADERS + 2 CONTINUATION frames.
    let cnx =
        { zeroCnx with
            NextStreamId = 3u
            ActiveStreams = Map.ofList [ (1u, HttpStream.HalfClosedRemote 1u) ]
            OpenedStreams = [ (1u, 1u) ] }
        |> ConnectionState.withPendingHeader 1u (SizedBuffer.From bytes1)

    let expectedCnx = { cnx with PendingFields = ValueNone; HPackTable = table3 }

    // First CONTINUATION without END_HEADERS accumulates into pending buffer
    let cnxAfterFirst =
        Frame.continuation 1u bytes2 |> ServerConnection.transition cnx |> fstv

    // Second CONTINUATION with END_HEADERS completes the header block
    Frame.continuation 1u bytes3
    |> Frame.withFlags ContinuationFlags.END_HEADERS
    |> ServerConnection.transition cnxAfterFirst
    |> shouldEqual (Transition.headerFields (HttpStream.HalfClosedRemote 1u) (fields1 @ fields2 @ fields3) expectedCnx)

// End-to-end test: HEADERS with END_STREAM but no END_HEADERS, then CONTINUATION completes
[<Test>]
let testEndToEndContinuationOnHalfClosedStream () =
    let fields1 =
        [ { Name = ":method"; Value = "GET" }
          { Name = ":scheme"; Value = "https" }
          { Name = ":path"; Value = "/resources" }
          { Name = ":authority"; Value = "example.com" } ]
        |> List.map FieldPack.Default

    let fields2 =
        [ { Name = "user-agent"; Value = "Mozilla/5.0" } ] |> List.map FieldPack.Default

    let bytes1, table1 = Table.encodeFieldsMem zeroTbl fields1
    let bytes2, table2 = Table.encodeFieldsMem table1 fields2

    // HEADERS with END_STREAM (no END_HEADERS) opens stream in HalfClosed state
    let cnx1 =
        { zeroCnx with
            NextStreamId = 3u
            ActiveStreams = Map.ofList [ (1u, HttpStream.HalfClosedRemote 1u) ]
            OpenedStreams = [ (1u, 1u) ] }
        |> ConnectionState.withPendingHeader 1u (SizedBuffer.From bytes1)

    let expectedCnx = { cnx1 with PendingFields = ValueNone; HPackTable = table2 }

    Frame.headers 1u bytes1
    |> Frame.withFlags HeadersFlags.END_STREAM
    |> ServerConnection.transition zeroCnx
    |> shouldEqual (Transition.pending cnx1)

    // CONTINUATION with END_HEADERS completes the header block
    Frame.continuation 1u bytes2
    |> Frame.withFlags ContinuationFlags.END_HEADERS
    |> ServerConnection.transition cnx1
    |> shouldEqual (Transition.headerFields (HttpStream.HalfClosedRemote 1u) (fields1 @ fields2) expectedCnx)

// Test trailer fields split across HEADERS + CONTINUATION on an Open stream
[<Test>]
let testTrailerContinuationOnOpenStream () =
    let headerFields =
        [ { Name = ":method"; Value = "POST" }
          { Name = ":scheme"; Value = "https" }
          { Name = ":path"; Value = "/api" }
          { Name = ":authority"; Value = "example.com" } ]
        |> List.map FieldPack.Default

    let trailerFields1 =
        [ { Name = "x-trailer-1"; Value = "value1" } ] |> List.map FieldPack.Default

    let trailerFields2 =
        [ { Name = "x-trailer-2"; Value = "value2" } ] |> List.map FieldPack.Default

    let _, table1 = Table.encodeFieldsMem zeroTbl headerFields
    let trailerBytes1, table2 = Table.encodeFieldsMem table1 trailerFields1
    let trailerBytes2, table3 = Table.encodeFieldsMem table2 trailerFields2

    // Pre-establish stream 1 as Open, then send trailer HEADERS with END_STREAM but without END_HEADERS
    let openCnx =
        { zeroCnx with
            NextStreamId = 3u
            HPackTable = table1
            ActiveStreams = Map.ofList [ (1u, HttpStream.Open 1u) ]
            OpenedStreams = [ (1u, 1u) ] }

    let halfClosedCnx =
        { openCnx with
            ActiveStreams = Map.ofList [ (1u, HttpStream.HalfClosedRemote 1u) ] }
        |> ConnectionState.withPendingTrailer 1u (SizedBuffer.From trailerBytes1)

    let expectedCnx =
        { halfClosedCnx with PendingFields = ValueNone; HPackTable = table3 }

    Frame.headers 1u trailerBytes1
    |> Frame.withFlags HeadersFlags.END_STREAM
    |> ServerConnection.transition openCnx
    |> shouldEqual (Transition.pending halfClosedCnx)

    // CONTINUATION with END_HEADERS completes the trailer block
    Frame.continuation 1u trailerBytes2
    |> Frame.withFlags ContinuationFlags.END_HEADERS
    |> ServerConnection.transition halfClosedCnx
    |> should equal
    <| Transition.trailerFields (HttpStream.HalfClosedRemote 1u) (trailerFields1 @ trailerFields2) expectedCnx


// Test multiple CONTINUATION frames for trailers on an Open stream
[<Test>]
let testMultipleTrailerContinuationsOnOpenStream () =
    let headerFields =
        [ { Name = ":method"; Value = "GET" }
          { Name = ":scheme"; Value = "https" }
          { Name = ":path"; Value = "/resources" }
          { Name = ":authority"; Value = "example.com" } ]
        |> List.map FieldPack.Default

    let trailerFields1 =
        [ { Name = "x-trailer-1"; Value = "a" } ] |> List.map FieldPack.Default

    let trailerFields2 =
        [ { Name = "x-trailer-2"; Value = "b" } ] |> List.map FieldPack.Default

    let trailerFields3 =
        [ { Name = "x-trailer-3"; Value = "c" } ] |> List.map FieldPack.Default

    let _, table1 = Table.encodeFieldsMem zeroTbl headerFields
    let trailerBytes1, table2 = Table.encodeFieldsMem table1 trailerFields1
    let trailerBytes2, table3 = Table.encodeFieldsMem table2 trailerFields2
    let trailerBytes3, table4 = Table.encodeFieldsMem table3 trailerFields3

    // Stream becomes HalfClosedRemote while a trailer block is split across HEADERS + 2 CONTINUATION frames
    let openCnx =
        { zeroCnx with
            NextStreamId = 3u
            HPackTable = table1
            ActiveStreams = Map.ofList [ (1u, HttpStream.Open 1u) ]
            OpenedStreams = [ (1u, 1u) ] }

    let halfClosedCnx =
        { openCnx with
            ActiveStreams = Map.ofList [ (1u, HttpStream.HalfClosedRemote 1u) ] }
        |> ConnectionState.withPendingTrailer 1u (SizedBuffer.From trailerBytes1)

    let expectedCnx =
        { halfClosedCnx with PendingFields = ValueNone; HPackTable = table4 }

    Frame.headers 1u trailerBytes1
    |> Frame.withFlags HeadersFlags.END_STREAM
    |> ServerConnection.transition openCnx
    |> shouldEqual (Transition.pending halfClosedCnx)

    // First CONTINUATION without END_HEADERS accumulates
    let cnxAfterFirst =
        Frame.continuation 1u trailerBytes2
        |> ServerConnection.transition halfClosedCnx
        |> fstv

    // Second CONTINUATION with END_HEADERS completes the trailer block
    Frame.continuation 1u trailerBytes3
    |> Frame.withFlags ContinuationFlags.END_HEADERS
    |> ServerConnection.transition cnxAfterFirst
    |> should equal
    <| Transition.trailerFields
        (HttpStream.HalfClosedRemote 1u)
        (trailerFields1 @ trailerFields2 @ trailerFields3)
        expectedCnx


// Test trailer continuation on HalfClosed stream (END_STREAM set on trailer HEADERS)
[<Test>]
let testTrailerContinuationOnHalfClosedStream () =
    let headerFields =
        [ { Name = ":method"; Value = "GET" }
          { Name = ":scheme"; Value = "https" }
          { Name = ":path"; Value = "/resources" }
          { Name = ":authority"; Value = "example.com" } ]
        |> List.map FieldPack.Default

    let trailerFields1 =
        [ { Name = "grpc-status"; Value = "0" } ] |> List.map FieldPack.Default

    let trailerFields2 =
        [ { Name = "grpc-message"; Value = "OK" } ] |> List.map FieldPack.Default

    let _, table1 = Table.encodeFieldsMem zeroTbl headerFields
    let trailerBytes1, table2 = Table.encodeFieldsMem table1 trailerFields1
    let trailerBytes2, table3 = Table.encodeFieldsMem table2 trailerFields2

    // END_STREAM on trailer HEADERS closes the remote side while waiting for CONTINUATION
    let openCnx =
        { zeroCnx with
            NextStreamId = 3u
            HPackTable = table1
            ActiveStreams = Map.ofList [ (1u, HttpStream.Open 1u) ]
            OpenedStreams = [ (1u, 1u) ] }

    let halfClosedCnx =
        { openCnx with
            ActiveStreams = Map.ofList [ (1u, HttpStream.HalfClosedRemote 1u) ] }
        |> ConnectionState.withPendingTrailer 1u (SizedBuffer.From trailerBytes1)

    let expectedCnx =
        { halfClosedCnx with PendingFields = ValueNone; HPackTable = table3 }

    Frame.headers 1u trailerBytes1
    |> Frame.withFlags HeadersFlags.END_STREAM
    |> ServerConnection.transition openCnx
    |> shouldEqual (Transition.pending halfClosedCnx)

    Frame.continuation 1u trailerBytes2
    |> Frame.withFlags ContinuationFlags.END_HEADERS
    |> ServerConnection.transition halfClosedCnx
    |> should equal
    <| Transition.trailerFields (HttpStream.HalfClosedRemote 1u) (trailerFields1 @ trailerFields2) expectedCnx
