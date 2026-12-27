module FryProxy.Tests.Http.ChunkTests

open System
open System.Buffers
open System.IO
open System.IO.Pipelines
open System.Text
open FryProxy.Http
open FryProxy.IO
open FsUnit
open NUnit.Framework

let private ascii (value: string) = Encoding.ASCII.GetBytes value
let private latin1 (value: string) = Encoding.Latin1.GetBytes value

let private buffer (bytes: byte[]) = MemoryByteSource(bytes.AsMemory())

let private encodeToPipeCases =
    let tc name (chunk: Chunk) (expected: byte[]) =
        TestCaseData(chunk, expected).SetName(name)

    let payload = "\u0000\u00ffA"
    let hexPayload = "0123456789abcdef"

    [ tc "empty content chunk" <| Chunk.ofBuffer (buffer [||]) <| ascii "0\r\n\r\n"
      tc "empty trailer chunk" (Chunk.ofTrailer []) (ascii "0\r\n\r\n")

      tc "binary content chunk"
      <| Chunk.ofBuffer (buffer (latin1 payload))
      <| latin1 $"3\r\n{payload}\r\n"

      tc "chunk with header extension"
      <| { ChunkHeader = { Size = 2UL; Extensions = [ "name=value" ] }
           Body = Content(buffer [| 1uy; 2uy |]) }
      <| ascii "2;name=value\r\n\u0001\u0002\r\n"

      tc "chunk size is encoded as hexadecimal octets"
      <| Chunk.ofBuffer (buffer <| ascii hexPayload)
      <| ascii $"10\r\n{hexPayload}\r\n"

      tc "chunk with multiple token and quoted extensions"
      <| { ChunkHeader = { Size = 1UL; Extensions = [ "flag"; "name=value"; "quoted=\"two words\"" ] }
           Body = Content(buffer [| 128uy |]) }
      <| latin1 "1;flag;name=value;quoted=\"two words\"\r\n\u0080\r\n"

      tc "trailer chunk with fields"
      <| Chunk.ofTrailer [ { Name = "X-Checksum"; Value = "yes" }; { Name = "X-Count"; Value = "3" } ]
      <| ascii "0\r\nX-Checksum: yes\r\nX-Count: 3\r\n\r\n"

      tc "last chunk with extension and trailer"
      <| { ChunkHeader = { Size = 0UL; Extensions = [ "end=yes" ] }
           Body = Trailer [ { Name = "X-Checksum"; Value = "done" } ] }
      <| ascii "0;end=yes\r\nX-Checksum: done\r\n\r\n" ]

let private asyncChunks chunks =
    match MessageBody.chunkedFromSeq chunks with
    | Chunked chunks -> chunks
    | _ -> failwith "Expected a chunked message body."

let private encodeSequenceToPipeCases =
    let tc name (chunks: Chunk list) (expected: byte[]) =
        TestCaseData(chunks, expected).SetName(name)

    [ tc "empty chunk sequence" [] [||]
      tc "multiple chunks with trailer fields"
      <| [ Chunk.ofBuffer (buffer <| ascii "abc")
           Chunk.ofBuffer (buffer <| ascii "!")
           Chunk.ofTrailer [ { Name = "X-Checksum"; Value = "yes" } ] ]
      <| ascii "3\r\nabc\r\n1\r\n!\r\n0\r\nX-Checksum: yes\r\n\r\n" ]

[<TestCaseSource(nameof encodeToPipeCases)>]
let testEncodeToPipe (chunk: Chunk) (expected: byte[]) =
    task {
        use stream = new MemoryStream()
        let writer = PipeWriter.Create(stream, StreamPipeWriterOptions(leaveOpen = true))

        try
            let! _ = Chunk.encodeToPipeAsync chunk writer
            stream.ToArray() |> should equal expected
        finally
            writer.Complete()
    }

[<TestCaseSource(nameof encodeSequenceToPipeCases)>]
let testEncodeSequenceToPipe (chunks: Chunk list) (expected: byte[]) =
    task {
        use stream = new MemoryStream()
        let writer = PipeWriter.Create(stream, StreamPipeWriterOptions(leaveOpen = true))

        try
            let! result = Chunk.encodeSequenceToPipeAsync (asyncChunks chunks) writer
            result |> should equal (FlushResult())
        finally
            writer.Complete()

        stream.ToArray() |> should equal expected
    }

[<Test>]
let ``encode sequence stops after a canceled flush`` () =
    task {
        let pipe = Pipe()

        let chunks =
            asyncChunks
                [ Chunk.ofBuffer (buffer <| ascii "abc")
                  Chunk.ofBuffer (buffer <| ascii "later") ]

        pipe.Writer.CancelPendingFlush()

        try
            let! result = Chunk.encodeSequenceToPipeAsync chunks pipe.Writer

            result |> should equal (FlushResult(true, false))

            let! read = pipe.Reader.ReadAsync()
            read.Buffer.ToArray() |> should equal (ascii "3\r\nabc")
            pipe.Reader.AdvanceTo(read.Buffer.End)
        finally
            pipe.Writer.Complete()
            pipe.Reader.Complete()
    }
