module FryProxy.Tests.Http2.ServerConnection.ContentLengthTransitionTests

#nowarn "3391"

open System
open FryProxy.Extension
open FryProxy.Http
open FryProxy.Http2
open FryProxy.Http2.Frames
open FryProxy.Http2.Hpack
open FryProxy.IO
open FsUnit
open NUnit.Framework

let private zeroTable = { Table.empty with Capacity = 0u }
let private emptyConn = { ConnectionState.Empty with HPackTable = zeroTable }

let private streamError sid code =
    StreamError(sid, code, EmptyByteSource.Instance)

let private streamErrorWithData sid code size =
    StreamError(sid, code, MemoryByteSource(ReadOnlyMemory(Array.create size 0uy)))

let private requestFields (contentLengths: string list) =
    [ { Name = ":method"; Value = "POST" }
      { Name = ":scheme"; Value = "https" }
      { Name = ":path"; Value = "/" }
      { Name = ":authority"; Value = "example.com" } ]
    @ (contentLengths
       |> List.map (fun value -> { Name = "content-length"; Value = value }))

let private requestHeaderFrame (contentLengths: string list) (endStream: bool) =
    let headerBytes, _ =
        Table.encodeRawFieldsMem zeroTable (requestFields contentLengths)

    let frame = Frame.headers 1u headerBytes |> Frame.withFlags HeadersFlags.END_HEADERS

    if endStream then
        Frame.withFlags HeadersFlags.END_STREAM frame
    else
        frame

let private dataFrame size endStream =
    let data = ReadOnlyMemory(Array.create size 0uy)
    let frame = Frame.binaryData 1u data

    if endStream then
        Frame.withFlags DataFlags.END_STREAM frame
    else
        frame

let private trailerContentLengthFrame (conn: ConnectionState) =
    let trailerBytes, _ =
        Table.encodeRawFieldsMem conn.HPackTable [ { Name = "content-length"; Value = "0" } ]

    Frame.headers 1u trailerBytes
    |> Frame.withFlags HeadersFlags.END_STREAM
    |> Frame.withFlags HeadersFlags.END_HEADERS

[<Test>]
let ``accepts content-length matched by one final DATA frame`` () =
    let struct (conn1, trans1) =
        ServerConnection.transition emptyConn (requestHeaderFrame [ "8" ] false)

    let s1 = { HttpStream.Open 1u with RemainingContent = ValueSome 8UL }

    trans1 |> should equal
    <| HeaderFields(s1, requestFields [ "8" ] |> List.map FieldPack.Default)

    let s2 =
        { HttpStream.Open 1u with
            State = HalfClosedRemote
            InboundWindow = FlowControl.DefaultWindowSize - 8
            RemainingContent = ValueSome 0UL }

    ServerConnection.transition conn1 (dataFrame 8 true) |> sndv |> should equal
    <| MessageBody(s2, MemoryByteSource(ReadOnlyMemory(Array.create 8 0uy)))

[<Test>]
let ``accepts content-length matched across multiple DATA frames`` () =
    let struct (conn1, trans1) =
        ServerConnection.transition emptyConn (requestHeaderFrame [ "8" ] false)

    let s1 = { HttpStream.Open 1u with RemainingContent = ValueSome 8UL }

    trans1 |> should equal
    <| HeaderFields(s1, requestFields [ "8" ] |> List.map FieldPack.Default)

    let s2 =
        { HttpStream.Open 1u with
            InboundWindow = FlowControl.DefaultWindowSize - 4
            RemainingContent = ValueSome 4UL }

    let struct (conn2, trans2) = ServerConnection.transition conn1 (dataFrame 4 false)

    trans2 |> should equal
    <| MessageBody(s2, MemoryByteSource(ReadOnlyMemory(Array.create 4 0uy)))

    let s3 =
        { HttpStream.Open 1u with
            State = HalfClosedRemote
            InboundWindow = FlowControl.DefaultWindowSize - 8
            RemainingContent = ValueSome 0UL }

    ServerConnection.transition conn2 (dataFrame 4 true) |> sndv |> should equal
    <| MessageBody(s3, MemoryByteSource(ReadOnlyMemory(Array.create 4 0uy)))

[<Test>]
let ``rejects DATA payload longer than content-length`` () =
    let struct (conn1, trans1) =
        ServerConnection.transition emptyConn (requestHeaderFrame [ "8" ] false)

    let s1 = { HttpStream.Open 1u with RemainingContent = ValueSome 8UL }

    trans1 |> should equal
    <| HeaderFields(s1, requestFields [ "8" ] |> List.map FieldPack.Default)

    ServerConnection.transition conn1 (dataFrame 9 false) |> sndv |> should equal
    <| streamErrorWithData 1u ErrorCode.PROTOCOL_ERROR 9

[<Test>]
let ``rejects final DATA frame that leaves content-length unsatisfied`` () =
    let struct (conn1, trans1) =
        ServerConnection.transition emptyConn (requestHeaderFrame [ "8" ] false)

    let s1 = { HttpStream.Open 1u with RemainingContent = ValueSome 8UL }

    trans1 |> should equal
    <| HeaderFields(s1, requestFields [ "8" ] |> List.map FieldPack.Default)

    ServerConnection.transition conn1 (dataFrame 7 true) |> sndv |> should equal
    <| streamErrorWithData 1u ErrorCode.PROTOCOL_ERROR 7

[<Test>]
let ``accepts empty final DATA frame for zero content-length`` () =
    let struct (conn1, trans1) =
        ServerConnection.transition emptyConn (requestHeaderFrame [ "0" ] false)

    let s1 = { HttpStream.Open 1u with RemainingContent = ValueSome 0UL }

    trans1 |> should equal
    <| HeaderFields(s1, requestFields [ "0" ] |> List.map FieldPack.Default)

    let s2 =
        { HttpStream.Open 1u with
            State = HalfClosedRemote
            RemainingContent = ValueSome 0UL }

    ServerConnection.transition conn1 (dataFrame 0 true) |> sndv |> should equal
    <| MessageBody(s2, MemoryByteSource.Empty)

[<Test>]
let ``accepts matching body when local side is half-closed`` () =
    let struct (conn1, trans1) =
        ServerConnection.transition emptyConn (requestHeaderFrame [ "8" ] false)

    let s1 = { HttpStream.Open 1u with RemainingContent = ValueSome 8UL }

    trans1 |> should equal
    <| HeaderFields(s1, requestFields [ "8" ] |> List.map FieldPack.Default)

    let conn2 =
        ConnectionState.updateStream { conn1.ActiveStreams[1u] with State = HalfClosedLocal } conn1

    let s2 =
        { HttpStream.Open 1u with
            State = Closed
            InboundWindow = FlowControl.DefaultWindowSize - 8
            RemainingContent = ValueSome 0UL }

    ServerConnection.transition conn2 (dataFrame 8 true) |> sndv |> should equal
    <| MessageBody(s2, MemoryByteSource(ReadOnlyMemory(Array.create 8 0uy)))

[<Test>]
let ``rejects short body when local side is half-closed`` () =
    let struct (conn1, trans1) =
        ServerConnection.transition emptyConn (requestHeaderFrame [ "8" ] false)

    let s1 = { HttpStream.Open 1u with RemainingContent = ValueSome 8UL }

    trans1 |> should equal
    <| HeaderFields(s1, requestFields [ "8" ] |> List.map FieldPack.Default)

    let conn2 = ConnectionState.updateStream { s1 with State = HalfClosedLocal } conn1

    ServerConnection.transition conn2 (dataFrame 7 true) |> sndv |> should equal
    <| streamErrorWithData 1u ErrorCode.PROTOCOL_ERROR 7

[<Test>]
let ``rejects DATA after remote side has ended stream`` () =
    let struct (conn1, trans1) =
        ServerConnection.transition emptyConn (requestHeaderFrame [ "8" ] false)

    let s1 = { HttpStream.Open 1u with RemainingContent = ValueSome 8UL }

    trans1 |> should equal
    <| HeaderFields(s1, requestFields [ "8" ] |> List.map FieldPack.Default)

    let struct (conn2, trans2) = ServerConnection.transition conn1 (dataFrame 8 true)

    let s2 =
        { HttpStream.Open 1u with
            State = HalfClosedRemote
            InboundWindow = FlowControl.DefaultWindowSize - 8
            RemainingContent = ValueSome 0UL }

    trans2 |> should equal
    <| MessageBody(s2, MemoryByteSource(ReadOnlyMemory(Array.create 8 0uy)))

    ServerConnection.transition conn2 (dataFrame 0 true) |> sndv |> should equal
    <| streamErrorWithData 1u ErrorCode.STREAM_CLOSED 0

[<Test>]
let ``reports STREAM_CLOSED for DATA on a closed stream while updating flow control window`` () =
    let struct (conn1, trans1) =
        ServerConnection.transition emptyConn (requestHeaderFrame [ "8" ] false)

    let s1 = { HttpStream.Open 1u with RemainingContent = ValueSome 8UL }

    trans1 |> should equal
    <| HeaderFields(s1, requestFields [ "8" ] |> List.map FieldPack.Default)

    let conn2 = { conn1 with ActiveStreams = Map.remove 1u conn1.ActiveStreams }
    let conn3 = { conn2 with InboundWindow = FlowControl.DefaultWindowSize - 1 }

    ServerConnection.transition conn2 (dataFrame 1 false) |> should equal
    <| struct (conn3, streamErrorWithData 1u ErrorCode.STREAM_CLOSED 1)

[<Test>]
let ``accepts zero content-length in HEADERS ending the stream`` () =
    let s1 =
        { HttpStream.Open 1u with
            State = HalfClosedRemote
            RemainingContent = ValueSome 0UL }

    let expectedFields = requestFields [ "0" ] |> List.map FieldPack.Default

    ServerConnection.transition emptyConn (requestHeaderFrame [ "0" ] true)
    |> sndv
    |> should equal
    <| HeaderFields(s1, expectedFields)

[<Test>]
let ``rejects nonzero content-length in HEADERS ending the stream`` () =
    ServerConnection.transition emptyConn (requestHeaderFrame [ "1" ] true)
    |> sndv
    |> should equal
    <| streamError 1u ErrorCode.PROTOCOL_ERROR

[<Test>]
let ``refuses request above GOAWAY last-stream limit`` () =
    let conn = { emptyConn with LastStreamId = ValueSome 0u }

    ServerConnection.transition conn (requestHeaderFrame [ "1" ] false)
    |> sndv
    |> should equal
    <| streamError 1u ErrorCode.REFUSED_STREAM

[<Test>]
let ``rejects nonzero content-length in fragmented HEADERS ending the stream`` () =
    let fields =
        [ { Name = ":method"; Value = "POST" }
          { Name = ":scheme"; Value = "https" }
          { Name = ":path"; Value = "/" }
          { Name = ":authority"; Value = "example.com" }
          { Name = "content-length"; Value = "1" } ]

    let headerBytes, _ = Table.encodeRawFieldsMem zeroTable fields
    let splitAt = headerBytes.Length / 2

    let headersFrame =
        Frame.headers 1u (headerBytes.Slice(0, splitAt))
        |> Frame.withFlags HeadersFlags.END_STREAM

    let continuationFrame =
        Frame.continuation 1u (headerBytes.Slice(splitAt))
        |> Frame.withFlags ContinuationFlags.END_HEADERS

    let struct (conn1, trans1) = ServerConnection.transition emptyConn headersFrame
    trans1 |> should equal <| TransitionResult.None

    ServerConnection.transition conn1 continuationFrame |> sndv |> should equal
    <| streamError 1u ErrorCode.PROTOCOL_ERROR

[<Test; Ignore("Malformed content-length values are currently treated as if the field were absent.")>]
let ``rejects malformed content-length values`` () =
    ServerConnection.transition emptyConn (requestHeaderFrame [ "invalid" ] false)
    |> sndv
    |> should equal
    <| streamError 1u ErrorCode.PROTOCOL_ERROR

[<Test; Ignore("Content-length parsing does not yet enforce the digits-only field grammar.")>]
let ``rejects leading plus sign in content-length`` () =
    ServerConnection.transition emptyConn (requestHeaderFrame [ "+8" ] false)
    |> sndv
    |> should equal
    <| streamError 1u ErrorCode.PROTOCOL_ERROR

[<Test; Ignore("Only the first content-length field is currently considered.")>]
let ``rejects conflicting duplicate content-length fields`` () =
    ServerConnection.transition emptyConn (requestHeaderFrame [ "8"; "9" ] false)
    |> sndv
    |> should equal
    <| streamError 1u ErrorCode.PROTOCOL_ERROR

[<Test; Ignore("Trailer validation does not yet prohibit content-length.")>]
let ``rejects content-length in trailers`` () =
    let struct (conn1, trans1) =
        ServerConnection.transition emptyConn (requestHeaderFrame [ "0" ] false)

    let s1 = { HttpStream.Open 1u with RemainingContent = ValueSome 0UL }

    trans1 |> should equal
    <| HeaderFields(s1, requestFields [ "0" ] |> List.map FieldPack.Default)

    ServerConnection.transition conn1 (trailerContentLengthFrame conn1)
    |> sndv
    |> should equal
    <| streamError 1u ErrorCode.PROTOCOL_ERROR
