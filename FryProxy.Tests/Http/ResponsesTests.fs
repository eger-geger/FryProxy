module FryProxy.Tests.Http.ResponsesTests

open System
open System.Buffers
open System.IO
open System.IO.Pipelines
open System.Net.Http
open System.Text

open FryProxy.IO
open FryProxy.Http
open FryProxy.Http.Fields

open FsUnit
open NUnit.Framework

let private ascii (value: string) = Encoding.ASCII.GetBytes value

let private buffer (bytes: byte[]) = MemoryByteSource(bytes.AsMemory())

let private responseHeader fields : ResponseMessageHead =
    { StatusLine = StatusLine.create HTTP11 200us "OK"; Fields = fields }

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

[<Test>]
let traceTest () =
    let req: RequestMessage =
        { RequestHead =
            { RequestLine = { Method = HttpMethod.Trace; Version = HTTP11; Target = "/" }
              Fields =
                [ FieldOf { Host = "localhost" }
                  FieldOf { MaxForwards = 5u }
                  FieldOf { Via = [ { Protocol = "HTTP"; Name = "nginx"; Comment = "" } ] } ] }
          Body = MessageBody.Empty }

    let responseBody =
        "TRACE / HTTP/1.1\r\n\
         Host: localhost\r\n\
         MaxForwards: 5\r\n\
         Via: HTTP nginx\r\n\
         \r\n"
        |> Encoding.ASCII.GetBytes

    let resp: ResponseMessage =
        { ResponseHead =
            { StatusLine = StatusLine.createDefault 200us
              Fields =
                [ FieldOf ContentType.MessageHttp
                  FieldOf { ContentLength = uint64 responseBody.Length } ] }
          Body = MessageBody.Sized(MemoryByteSource(responseBody)) }

    Response.trace req |> should equal resp

let private headerCases =
    [ TestCaseData(responseHeader []).Returns(ascii "HTTP/1.1 200 OK\r\n\r\n").SetName("response header without fields")
      TestCaseData(responseHeader [ { Name = "Content-Length"; Value = "3" } ])
          .Returns(ascii "HTTP/1.1 200 OK\r\nContent-Length: 3\r\n\r\n")
          .SetName("response header with fields") ]

[<TestCaseSource(nameof headerCases)>]
let testEncodeHeaderToPipe (header: ResponseMessageHead) =
    let writer = ArrayBufferWriter()
    Response.encodeHeaderToPipe header writer
    writer.WrittenSpan.ToArray()

[<Test>]
let ``encodeToPipeAsync writes response header and body`` () =
    task {
        let message: ResponseMessage =
            { ResponseHead = responseHeader [ { Name = "Content-Length"; Value = "7" } ]
              Body = Sized(buffer <| ascii "payload") }

        let! actual = capture (Response.encodeToPipeAsync message)

        actual
        |> should equal (ascii "HTTP/1.1 200 OK\r\nContent-Length: 7\r\n\r\npayload")
    }

[<Test>]
let ``encodeToPipeAsync stops after a canceled header flush`` () =
    task {
        let pipe = Pipe()

        let message: ResponseMessage =
            { ResponseHead = responseHeader [ { Name = "Content-Length"; Value = "4" } ]
              Body = Sized(buffer <| ascii "body") }

        pipe.Writer.CancelPendingFlush()

        try
            let! _ = Response.encodeToPipeAsync message pipe.Writer

            let! read = pipe.Reader.ReadAsync()

            read.Buffer.ToArray()
            |> should equal (ascii "HTTP/1.1 200 OK\r\nContent-Length: 4\r\n\r\n")

            pipe.Reader.AdvanceTo(read.Buffer.End)
        finally
            pipe.Writer.Complete()
            pipe.Reader.Complete()
    }
