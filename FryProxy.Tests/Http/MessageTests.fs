module FryProxy.Tests.Http.MessageTests

open System
open System.IO
open System.IO.Pipelines
open System.Text
open FryProxy.Http
open FryProxy.IO
open NUnit.Framework

let private ascii (value: string) = Encoding.ASCII.GetBytes value

let private buffer (bytes: byte[]) = MemoryByteSource(bytes.AsMemory())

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
