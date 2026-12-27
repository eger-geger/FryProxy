module FryProxy.Tests.Http.MessageBodyTests

open System
open FryProxy.Http
open FryProxy.IO
open FsUnit
open NUnit.Framework

let private buffer (bytes: byte[]) =
    MemoryByteSource(bytes.AsMemory()) :> IByteSource

[<Test>]
let ``sized body materializes exact bytes`` () =
    task {
        let source = [| 1uy; 2uy; 3uy |]
        let! result = MessageBody.read (Sized(buffer source))

        result.ToArray() |> should equal source
    }

[<Test>]
let ``chunked body materializes content in order`` () =
    task {
        let body =
            MessageBody.chunkedFromSeq
                [ Chunk.ofBuffer (buffer [| 1uy; 2uy |])
                  Chunk.ofBuffer (MemoryByteSource.Empty :> IByteSource)
                  Chunk.ofBuffer (buffer [| 3uy; 4uy |])
                  Chunk.empty ]

        let! result = MessageBody.read body

        result.ToArray() |> should equal [| 1uy; 2uy; 3uy; 4uy |]
    }
