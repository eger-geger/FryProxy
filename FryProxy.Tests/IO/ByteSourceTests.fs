module FryProxy.Tests.IO.ByteSourceTests

open System.IO
open System.IO.Pipelines
open FryProxy.IO
open FsUnit
open FsUnitTyped
open NUnit.Framework

[<Test>]
let ``writes exact bytes from full and sliced sources`` () =
    task {
        use output = new MemoryStream()

        let writer = PipeWriter.Create(output, StreamPipeWriterOptions(leaveOpen = true))

        let fullSource = MemoryByteSource([| 1uy; 2uy; 3uy; 4uy |]) :> IByteSource
        let! fullResult = fullSource.CopyToPipeAsync writer
        fullResult |> shouldEqual (FlushResult())

        let slicedSource = MemoryByteSource([| 5uy; 6uy; 7uy; 8uy |]) :> IByteSource
        let! sliceResult = slicedSource.Slice(1, 2UL).CopyToPipeAsync writer
        sliceResult |> shouldEqual (FlushResult())

        output.ToArray() |> should equal [| 1uy; 2uy; 3uy; 4uy; 6uy; 7uy |]
    }

[<Test>]
let ``reads a source into bytes and copies it to a stream`` () =
    task {
        let expected = [| 1uy; 2uy; 3uy |]
        let readSource = MemoryByteSource(expected) :> IByteSource

        let! bytes = readSource.ReadAsync()
        bytes |> should equal expected

        use output = new MemoryStream()
        let streamSource = MemoryByteSource(expected) :> IByteSource

        do! streamSource.CopyToStreamAsync(output)
        output.ToArray() |> should equal expected
    }
