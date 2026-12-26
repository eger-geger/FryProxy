module FryProxy.Tests.Http.RequestTests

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
        { RequestLine = RequestLine.create11 HttpMethod.Get "/"
          Fields = [ { Name = "Host"; Value = "example.test" } ] }
      Body = body }

let private requestHeader fields : RequestHeader =
    { RequestLine = RequestLine.create11 HttpMethod.Get "/"; Fields = fields }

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

let private headerCases =
    [ TestCaseData(requestHeader []).Returns(ascii "GET / HTTP/1.1\r\n\r\n").SetName("request header without fields")
      TestCaseData(requestHeader [ { Name = "Host"; Value = "example.test" } ])
          .Returns(ascii "GET / HTTP/1.1\r\nHost: example.test\r\n\r\n")
          .SetName("request header with fields") ]

[<TestCaseSource(nameof headerCases)>]
let testEncodeHeaderToPipe (header: RequestHeader) =
    let writer = ArrayBufferWriter()
    Request.encodeHeaderToPipe header writer
    writer.WrittenSpan.ToArray()

[<Test>]
let ``serializeHeader writes encoded header to memory`` () =
    Request.serializeHeader (requestHeader [ { Name = "Host"; Value = "example.test" } ])
    |> should equal (ascii "GET / HTTP/1.1\r\nHost: example.test\r\n\r\n")

let private encodeMessageCases =
    let tc name (message: RequestMessage) expected =
        TestCaseData(message).Returns(expected).SetName(name)

    [ tc "request with empty body" (request MessageBody.Empty)
      <| ascii "GET / HTTP/1.1\r\nHost: example.test\r\n\r\n"

      tc "request with sized body" (request <| Sized(buffer <| ascii "payload"))
      <| ascii "GET / HTTP/1.1\r\nHost: example.test\r\n\r\npayload"

      tc "request with chunked body"
      <| (MessageBody.chunkedFromSeq >> request)
          [ Chunk.ofBuffer (buffer <| ascii "abc")
            Chunk.ofTrailer [ { Name = "X-Checksum"; Value = "yes" } ] ]
      <| ascii "GET / HTTP/1.1\r\nHost: example.test\r\n\r\n3\r\nabc\r\n0\r\nX-Checksum: yes\r\n\r\n" ]

[<TestCaseSource(nameof encodeMessageCases)>]
let testEncodeToPipeAsync (message: RequestMessage) =
    capture (Request.encodeToPipeAsync message)

[<Test>]
let ``encodeToPipeAsync stops after a canceled header flush`` () =
    task {
        let pipe = Pipe()
        let message = request (Sized(buffer <| ascii "body"))
        pipe.Writer.CancelPendingFlush()

        try
            let! _ = Request.encodeToPipeAsync message pipe.Writer

            let! read = pipe.Reader.ReadAsync()

            read.Buffer.ToArray()
            |> should equal (ascii "GET / HTTP/1.1\r\nHost: example.test\r\n\r\n")

            pipe.Reader.AdvanceTo(read.Buffer.End)
        finally
            pipe.Writer.Complete()
            pipe.Reader.Complete()
    }
