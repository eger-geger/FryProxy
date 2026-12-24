module FryProxy.Tests.Http.MessageTests

open System
open System.Buffers
open System.IO
open System.IO.Pipelines
open System.Net.Http
open System.Text
open FryProxy.Http
open FryProxy.IO
open FsUnit
open NUnit.Framework

let private ascii (value: string) = Encoding.ASCII.GetBytes value

let private buffer (bytes: byte[]) = MemoryByteSeq(bytes.AsMemory())

let private request body : RequestMessage =
    { Header =
        { StartLine = RequestLine.create11 HttpMethod.Get "/"
          Fields = [ { Name = "Host"; Value = "example.test" } ] }
      Body = body }

let private requestHeader fields : RequestHeader =
    { StartLine = RequestLine.create11 HttpMethod.Get "/"; Fields = fields }

let private responseHeader fields : ResponseHeader =
    { StartLine = StatusLine.create (Version(1, 1)) 200us "OK"; Fields = fields }

let private capture (encode: WriterTask) =
    task {
        use stream = new MemoryStream()
        let writer = PipeWriter.Create(stream, StreamPipeWriterOptions(leaveOpen = true))

        try
            let! _ = encode writer
            return stream.ToArray()
        finally
            writer.Complete()
    }

let private requestHeaderCases =
    [ TestCaseData(requestHeader []).Returns(ascii "GET / HTTP/1.1\r\n\r\n").SetName("request header without fields")

      TestCaseData(requestHeader [ { Name = "Host"; Value = "example.test" } ])
          .Returns(ascii "GET / HTTP/1.1\r\nHost: example.test\r\n\r\n")
          .SetName("request header with fields") ]

[<TestCaseSource(nameof requestHeaderCases)>]
let testEncodeRequestHeaderToPipe (header: RequestHeader) =
    let writer = ArrayBufferWriter()
    Message.encodeHeaderToPipe header writer
    writer.WrittenSpan.ToArray()

let private responseHeaderCases =
    [ TestCaseData(responseHeader []).Returns(ascii "HTTP/1.1 200 OK\r\n\r\n").SetName("response header without fields")
      TestCaseData(responseHeader [ { Name = "Content-Length"; Value = "3" } ])
          .Returns(ascii "HTTP/1.1 200 OK\r\nContent-Length: 3\r\n\r\n")
          .SetName("response header with fields") ]

[<TestCaseSource(nameof responseHeaderCases)>]
let testEncodeResponseHeaderToPipe (header: ResponseHeader) =
    let writer = ArrayBufferWriter()
    Message.encodeHeaderToPipe header writer
    writer.WrittenSpan.ToArray()

[<Test>]
let ``serializeHeader writes encoded header to memory`` () =
    Message.serializeHeader (requestHeader [ { Name = "Host"; Value = "example.test" } ])
    |> should equal (ascii "GET / HTTP/1.1\r\nHost: example.test\r\n\r\n")

let private encodeBodyCases =
    let tc name (body: MessageBody) (expected: byte[]) =
        TestCaseData(body).Returns(expected).SetName(name)

    [ tc "empty message body" MessageBody.Empty [||]
      tc "sized message body" (Sized(buffer <| ascii "payload")) (ascii "payload")
      tc "empty chunked message body" (MessageBody.chunkedFromSeq []) [||]

      tc "chunked message body with trailer"
      <| MessageBody.chunkedFromSeq
          [ Chunk.ofBuffer (buffer <| ascii "abc")
            Chunk.ofTrailer [ { Name = "X-Checksum"; Value = "yes" } ] ]
      <| ascii "3\r\nabc\r\n0\r\nX-Checksum: yes\r\n\r\n" ]

[<TestCaseSource(nameof encodeBodyCases)>]
let testEncodeBodyToPipeAsync (body: MessageBody) =
    capture (Message.encodeBodyToPipeAsync body)

let private encodeMessageCases =
    let tc name (message: RequestMessage) expected =
        TestCaseData(message).Returns(expected).SetName(name)

    [ tc "complete message with empty body" (request MessageBody.Empty)
      <| ascii "GET / HTTP/1.1\r\nHost: example.test\r\n\r\n"

      tc "complete message with sized body" (request <| Sized(buffer <| ascii "payload"))
      <| ascii "GET / HTTP/1.1\r\nHost: example.test\r\n\r\npayload"

      tc "complete message with chunked body"
      <| (MessageBody.chunkedFromSeq >> request)
          [ Chunk.ofBuffer (buffer <| ascii "abc")
            Chunk.ofTrailer [ { Name = "X-Checksum"; Value = "yes" } ] ]
      <| ascii "GET / HTTP/1.1\r\nHost: example.test\r\n\r\n3\r\nabc\r\n0\r\nX-Checksum: yes\r\n\r\n" ]

[<TestCaseSource(nameof encodeMessageCases)>]
let testEncodeToPipeAsync (message: RequestMessage) =
    capture (Message.encodeToPipeAsync message)

[<Test>]
let ``complete message stops after a canceled header flush`` () =
    task {
        let pipe = Pipe()
        let message = request (Sized(buffer <| ascii "body"))
        pipe.Writer.CancelPendingFlush()

        try
            let! _ = Message.encodeToPipeAsync message pipe.Writer

            let! read = pipe.Reader.ReadAsync()
            read.Buffer.ToArray() |> should equal (ascii "GET / HTTP/1.1\r\nHost: example.test\r\n\r\n")
            pipe.Reader.AdvanceTo(read.Buffer.End)
        finally
            pipe.Writer.Complete()
            pipe.Reader.Complete()
    }
