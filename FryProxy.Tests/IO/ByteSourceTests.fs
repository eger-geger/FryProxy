module FryProxy.Tests.IO.ByteSourceTests

open System
open System.Buffers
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

[<Test>]
let ``memory and empty sources discard without changing their bytes`` () =
    task {
        let expected = [| 1uy; 2uy; 3uy |]
        let source = MemoryByteSource(expected) :> IByteSource

        do! source.DiscardAsync()

        let actual = Array.zeroCreate<byte> expected.Length
        do! source.CopyToMemoryAsync(actual.AsMemory())
        actual |> should equal expected

        do! EmptyByteSource.Instance.DiscardAsync()
    }

[<Test>]
let ``empty byte source is reusable and copies without touching destinations`` () =
    task {
        let source = EmptyByteSource.Instance
        source.Size |> should equal 0UL
        Object.ReferenceEquals(source, EmptyByteSource.Instance) |> should equal true
        Object.ReferenceEquals(source, source.Slice(0, 0UL)) |> should equal true

        let destination = [| 1uy; 2uy |]
        do! source.CopyToMemoryAsync(destination.AsMemory())
        destination |> should equal [| 1uy; 2uy |]

        let pipe = Pipe()
        pipe.Writer.Write("foo"B)

        let! result = source.CopyToPipeAsync(pipe.Writer)
        result |> shouldEqual (FlushResult())

        let mutable pendingRead = Unchecked.defaultof<ReadResult>
        pipe.Reader.TryRead(&pendingRead) |> should equal false

        let! flushResult = pipe.Writer.FlushAsync()
        flushResult |> shouldEqual (FlushResult())

        let! readResult = pipe.Reader.ReadAsync()
        readResult.Buffer.FirstSpan.ToArray() |> should equal "foo"B
        pipe.Reader.AdvanceTo(readResult.Buffer.End)
    }

[<Test>]
let ``empty byte source rejects nonempty slices`` () =
    let source = EmptyByteSource.Instance

    Assert.Throws<ArgumentOutOfRangeException>(fun () -> source.Slice(-1, 0UL) |> ignore)
    |> ignore

    Assert.Throws<ArgumentOutOfRangeException>(fun () -> source.Slice(0, 1UL) |> ignore)
    |> ignore
