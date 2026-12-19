module FryProxy.Tests.IO.ByteBufferTests

open System
open System.IO
open System.IO.Pipelines
open FryProxy.IO
open FsUnit
open FsUnitTyped
open NUnit.Framework

[<Test>]
let ``writes exact bytes for full and sliced buffers`` () =
    task {
        use output = new MemoryStream()
        
        let buffer = MemoryByteSeq([| 1uy; 2uy; 3uy; 4uy |]) :> IByteBuffer

        let writer = PipeWriter.Create(output, StreamPipeWriterOptions(leaveOpen = true))

        let! fullResult = buffer.CopyToAsync writer
        fullResult |> shouldEqual (FlushResult())

        let! sliceResult = buffer.Slice(1, 2UL).CopyToAsync writer
        sliceResult |> shouldEqual (FlushResult())

        output.ToArray() |> should equal [| 1uy; 2uy; 3uy; 4uy; 2uy; 3uy |]
    }
