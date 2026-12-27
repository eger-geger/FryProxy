module FryProxy.Tests.IO.PooledByteSourceTests

open System
open System.IO
open System.IO.Pipelines
open FryProxy.IO
open FsUnit
open FsUnitTyped
open NUnit.Framework

[<Test>]
let ``copies sliced bytes to memory and notifies with full buffer size`` () =
    task {
        let mutable notified = None
        let source = MemoryByteSource([| 1uy; 2uy; 3uy; 4uy |])

        let! pooled = PooledByteSource.FromBuffer(source, fun size -> notified <- Some size)

        let destination = [| 0uy; 0uy; 0uy; 0uy |]

        do! (pooled :> IByteSource).Slice(1, 2UL).CopyToMemoryAsync(destination.AsMemory())

        destination |> should equal [| 2uy; 3uy; 0uy; 0uy |]
        notified |> should equal (Some 4)

        return!
            Assert.ThrowsAsync<InvalidOperationException>(fun () ->
                (pooled :> IByteSource).CopyToMemoryAsync(destination.AsMemory()).AsTask())
            |> Task.ignore<_>
    }

[<Test>]
let ``copies to pipe writer and notifies when consumed`` () =
    task {
        let mutable notified = None
        let source = MemoryByteSource([| 5uy; 6uy; 7uy |]) :> IByteSource
        let! pooled = PooledByteSource.FromBuffer(source, fun size -> notified <- Some size)
        use output = new MemoryStream()
        let writer = PipeWriter.Create(output, StreamPipeWriterOptions(leaveOpen = true))

        let! flushResult = (pooled :> IByteSource).CopyToPipeAsync(writer)
        writer.Complete()

        flushResult |> shouldEqual (FlushResult())
        output.ToArray() |> should equal [| 5uy; 6uy; 7uy |]
        notified |> should equal (Some 3)

        return!
            Assert.ThrowsAsync<InvalidOperationException>(fun () ->
                (pooled :> IByteSource).CopyToPipeAsync(writer).AsTask())
            |> Task.ignore<_>
    }

[<Test>]
let ``rejects insufficient memory without consuming pooled buffer`` () =
    task {
        let mutable notified = None
        let source = MemoryByteSource([| 1uy; 2uy; 3uy |]) :> IByteSource
        let! pooled = PooledByteSource.FromBuffer(source, fun size -> notified <- Some size)
        let buffer = pooled :> IByteSource

        let! _ = Assert.ThrowsAsync<ArgumentException>(fun () -> buffer.CopyToMemoryAsync([| 0uy |].AsMemory()).AsTask())

        notified |> should equal None

        let destination = Array.zeroCreate<byte> 3
        do! buffer.CopyToMemoryAsync(destination.AsMemory())

        destination |> should equal [| 1uy; 2uy; 3uy |]
        notified |> should equal (Some 3)
    }

[<Test>]
let ``rejects slices outside the pooled buffer`` () =
    task {
        let source = MemoryByteSource([| 1uy; 2uy; 3uy; 4uy |]) :> IByteSource
        let! pooled = PooledByteSource.FromBuffer(source, ignore)
        let buffer = pooled :> IByteSource

        (fun () -> buffer.Slice(-1, 1UL) |> ignore)
        |> should throw typeof<ArgumentOutOfRangeException>

        (fun () -> buffer.Slice(2, 3UL) |> ignore)
        |> should throw typeof<ArgumentOutOfRangeException>
    }
