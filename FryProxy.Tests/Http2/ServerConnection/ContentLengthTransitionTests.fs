module FryProxy.Tests.Http2.ServerConnection.ContentLengthTransitionTests

#nowarn "3391"

open System
open FryProxy.Http
open FryProxy.Http2
open FryProxy.Http2.Frames
open FryProxy.Http2.Hpack
open FryProxy.IO
open FsUnit
open NUnit.Framework

let private zeroTable = { Table.empty with Capacity = 0u }
let private emptyConn = { ServerConnection.Empty with HPackTable = zeroTable }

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
    let struct (conn1, actual1) =
        ServerConnection.transition emptyConn (requestHeaderFrame [ "8" ] false)

    actual1 |> should equal
    <| HeaderFields(
        { H2Stream.Open 1u with DataBudget = ValueSome 8UL },
        requestFields [ "8" ] |> List.map FieldPack.Default
    )

    let struct (_, actual2) = ServerConnection.transition conn1 (dataFrame 8 true)

    actual2 |> should equal
    <| MessageBody(
        { H2Stream.Open 1u with State = HalfClosedRemote; DataBudget = ValueSome 0UL },
        MemoryByteSeq(ReadOnlyMemory(Array.create 8 0uy)) :> IByteBuffer
    )

[<Test>]
let ``accepts content-length matched across multiple DATA frames`` () =
    let struct (conn1, actual1) =
        ServerConnection.transition emptyConn (requestHeaderFrame [ "8" ] false)

    actual1 |> should equal
    <| HeaderFields(
        { H2Stream.Open 1u with DataBudget = ValueSome 8UL },
        requestFields [ "8" ] |> List.map FieldPack.Default
    )

    let struct (conn2, actual2) = ServerConnection.transition conn1 (dataFrame 4 false)

    actual2 |> should equal
    <| MessageBody(
        { H2Stream.Open 1u with DataBudget = ValueSome 4UL },
        MemoryByteSeq(ReadOnlyMemory(Array.create 4 0uy)) :> IByteBuffer
    )

    let struct (_, actual3) = ServerConnection.transition conn2 (dataFrame 4 true)

    actual3 |> should equal
    <| MessageBody(
        { H2Stream.Open 1u with State = HalfClosedRemote; DataBudget = ValueSome 0UL },
        MemoryByteSeq(ReadOnlyMemory(Array.create 4 0uy)) :> IByteBuffer
    )

[<Test>]
let ``rejects DATA payload longer than content-length`` () =
    let struct (conn1, actual1) =
        ServerConnection.transition emptyConn (requestHeaderFrame [ "8" ] false)

    actual1 |> should equal
    <| HeaderFields(
        { H2Stream.Open 1u with DataBudget = ValueSome 8UL },
        requestFields [ "8" ] |> List.map FieldPack.Default
    )

    let struct (_, actual2) = ServerConnection.transition conn1 (dataFrame 9 false)
    actual2 |> should equal <| StreamError(1u, ErrorCode.PROTOCOL_ERROR)

[<Test>]
let ``rejects final DATA frame that leaves content-length unsatisfied`` () =
    let struct (conn1, actual1) =
        ServerConnection.transition emptyConn (requestHeaderFrame [ "8" ] false)

    actual1 |> should equal
    <| HeaderFields(
        { H2Stream.Open 1u with DataBudget = ValueSome 8UL },
        requestFields [ "8" ] |> List.map FieldPack.Default
    )

    let struct (_, actual2) = ServerConnection.transition conn1 (dataFrame 7 true)
    actual2 |> should equal <| StreamError(1u, ErrorCode.PROTOCOL_ERROR)

[<Test>]
let ``accepts empty final DATA frame for zero content-length`` () =
    let struct (conn1, actual1) =
        ServerConnection.transition emptyConn (requestHeaderFrame [ "0" ] false)

    actual1 |> should equal
    <| HeaderFields(
        { H2Stream.Open 1u with DataBudget = ValueSome 0UL },
        requestFields [ "0" ] |> List.map FieldPack.Default
    )

    let struct (_, actual2) = ServerConnection.transition conn1 (dataFrame 0 true)

    actual2 |> should equal
    <| MessageBody(
        { H2Stream.Open 1u with State = HalfClosedRemote; DataBudget = ValueSome 0UL },
        MemoryByteSeq(ReadOnlyMemory(Array.empty<byte>)) :> IByteBuffer
    )

[<Test>]
let ``accepts matching body when local side is half-closed`` () =
    let struct (conn1, actual1) =
        ServerConnection.transition emptyConn (requestHeaderFrame [ "8" ] false)

    actual1 |> should equal
    <| HeaderFields(
        { H2Stream.Open 1u with DataBudget = ValueSome 8UL },
        requestFields [ "8" ] |> List.map FieldPack.Default
    )

    let stream = conn1.ActiveStreams[1u]

    let conn2 = ConnectionState.addStream { stream with State = HalfClosedLocal } conn1

    let struct (_, actual2) = ServerConnection.transition conn2 (dataFrame 8 true)

    actual2 |> should equal
    <| MessageBody(
        { H2Stream.Open 1u with State = Closed; DataBudget = ValueSome 0UL },
        MemoryByteSeq(ReadOnlyMemory(Array.create 8 0uy)) :> IByteBuffer
    )

[<Test>]
let ``rejects short body when local side is half-closed`` () =
    let struct (conn1, actual1) =
        ServerConnection.transition emptyConn (requestHeaderFrame [ "8" ] false)

    actual1 |> should equal
    <| HeaderFields(
        { H2Stream.Open 1u with DataBudget = ValueSome 8UL },
        requestFields [ "8" ] |> List.map FieldPack.Default
    )

    let stream = conn1.ActiveStreams[1u]

    let conn2 = ConnectionState.addStream { stream with State = HalfClosedLocal } conn1

    let struct (_, actual2) = ServerConnection.transition conn2 (dataFrame 7 true)
    actual2 |> should equal <| StreamError(1u, ErrorCode.PROTOCOL_ERROR)

[<Test>]
let ``rejects DATA after remote side has ended stream`` () =
    let struct (conn1, actual1) =
        ServerConnection.transition emptyConn (requestHeaderFrame [ "8" ] false)

    actual1 |> should equal
    <| HeaderFields(
        { H2Stream.Open 1u with DataBudget = ValueSome 8UL },
        requestFields [ "8" ] |> List.map FieldPack.Default
    )

    let struct (conn2, actual2) = ServerConnection.transition conn1 (dataFrame 8 true)

    actual2 |> should equal
    <| MessageBody(
        { H2Stream.Open 1u with State = HalfClosedRemote; DataBudget = ValueSome 0UL },
        MemoryByteSeq(ReadOnlyMemory(Array.create 8 0uy)) :> IByteBuffer
    )

    let struct (_, actual3) = ServerConnection.transition conn2 (dataFrame 0 true)
    actual3 |> should equal <| StreamError(1u, ErrorCode.STREAM_CLOSED)

[<Test>]
let ``rejects DATA on an already closed stream at connection level`` () =
    let struct (conn1, actual1) =
        ServerConnection.transition emptyConn (requestHeaderFrame [ "8" ] false)

    actual1 |> should equal
    <| HeaderFields(
        { H2Stream.Open 1u with DataBudget = ValueSome 8UL },
        requestFields [ "8" ] |> List.map FieldPack.Default
    )

    let connClosed = { conn1 with ActiveStreams = Map.remove 1u conn1.ActiveStreams }

    let struct (_, actual2) = ServerConnection.transition connClosed (dataFrame 0 true)
    actual2 |> should equal <| ConnectionError ErrorCode.STREAM_CLOSED

[<Test>]
let ``accepts zero content-length in HEADERS ending the stream`` () =
    let struct (_, actual) =
        ServerConnection.transition emptyConn (requestHeaderFrame [ "0" ] true)

    actual |> should equal
    <| HeaderFields(
        { H2Stream.Open 1u with State = HalfClosedRemote; DataBudget = ValueSome 0UL },
        requestFields [ "0" ] |> List.map FieldPack.Default
    )

[<Test>]
let ``rejects nonzero content-length in HEADERS ending the stream`` () =
    let struct (_, actual) =
        ServerConnection.transition emptyConn (requestHeaderFrame [ "1" ] true)

    actual |> should equal <| StreamError(1u, ErrorCode.PROTOCOL_ERROR)

[<Test>]
let ``refuses request above GOAWAY last-stream limit`` () =
    let conn = { emptyConn with LastStreamId = ValueSome 0u }

    let struct (_, actual) =
        ServerConnection.transition conn (requestHeaderFrame [ "1" ] false)

    actual |> should equal <| StreamError(1u, ErrorCode.REFUSED_STREAM)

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

    let struct (conn1, actual1) = ServerConnection.transition emptyConn headersFrame
    actual1 |> should equal <| TransitionResult.None

    let struct (_, actual2) = ServerConnection.transition conn1 continuationFrame
    actual2 |> should equal <| StreamError(1u, ErrorCode.PROTOCOL_ERROR)

[<Test; Ignore("Malformed content-length values are currently treated as if the field were absent.")>]
let ``rejects malformed content-length values`` () =
    let struct (_, actual) =
        ServerConnection.transition emptyConn (requestHeaderFrame [ "invalid" ] false)

    actual |> should equal <| StreamError(1u, ErrorCode.PROTOCOL_ERROR)

[<Test; Ignore("Content-length parsing does not yet enforce the digits-only field grammar.")>]
let ``rejects leading plus sign in content-length`` () =
    let struct (_, actual) =
        ServerConnection.transition emptyConn (requestHeaderFrame [ "+8" ] false)

    actual |> should equal <| StreamError(1u, ErrorCode.PROTOCOL_ERROR)

[<Test; Ignore("Only the first content-length field is currently considered.")>]
let ``rejects conflicting duplicate content-length fields`` () =
    let struct (_, actual) =
        ServerConnection.transition emptyConn (requestHeaderFrame [ "8"; "9" ] false)

    actual |> should equal <| StreamError(1u, ErrorCode.PROTOCOL_ERROR)

[<Test; Ignore("Trailer validation does not yet prohibit content-length.")>]
let ``rejects content-length in trailers`` () =
    let struct (conn1, actual1) =
        ServerConnection.transition emptyConn (requestHeaderFrame [ "0" ] false)

    actual1 |> should equal
    <| HeaderFields(
        { H2Stream.Open 1u with DataBudget = ValueSome 0UL },
        requestFields [ "0" ] |> List.map FieldPack.Default
    )

    let struct (_, actual2) =
        ServerConnection.transition conn1 (trailerContentLengthFrame conn1)

    actual2 |> should equal <| StreamError(1u, ErrorCode.PROTOCOL_ERROR)
