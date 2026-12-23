module FryProxy.Tests.Http.ChunkTests

open System
open System.IO
open System.IO.Pipelines
open System.Text
open FryProxy.Http
open FryProxy.IO
open FsUnit
open NUnit.Framework

let private ascii (value: string) = Encoding.ASCII.GetBytes value
let private latin1 (value: string) = Encoding.Latin1.GetBytes value

let private buffer (bytes: byte[]) = MemoryByteSeq(bytes.AsMemory())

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
      <| { Header = { Size = 2UL; Extensions = [ "name=value" ] }
           Body = Content(buffer [| 1uy; 2uy |]) }
      <| ascii "2;name=value\r\n\u0001\u0002\r\n"

      tc "chunk size is encoded as hexadecimal octets"
      <| Chunk.ofBuffer (buffer <| ascii hexPayload)
      <| ascii $"10\r\n{hexPayload}\r\n"

      tc "chunk with multiple token and quoted extensions"
      <| { Header = { Size = 1UL; Extensions = [ "flag"; "name=value"; "quoted=\"two words\"" ] }
           Body = Content(buffer [| 128uy |]) }
      <| latin1 "1;flag;name=value;quoted=\"two words\"\r\n\u0080\r\n"

      tc "trailer chunk with fields"
      <| Chunk.ofTrailer [ { Name = "X-Checksum"; Value = "yes" }; { Name = "X-Count"; Value = "3" } ]
      <| ascii "0\r\nX-Checksum: yes\r\nX-Count: 3\r\n\r\n"

      tc "last chunk with extension and trailer"
      <| { Header = { Size = 0UL; Extensions = [ "end=yes" ] }
           Body = Trailer [ { Name = "X-Checksum"; Value = "done" } ] }
      <| ascii "0;end=yes\r\nX-Checksum: done\r\n\r\n" ]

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
