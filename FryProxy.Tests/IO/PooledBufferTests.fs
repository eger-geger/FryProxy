module FryProxy.Tests.IO.PooledBufferTests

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
        let source = MemoryByteSeq([| 1uy; 2uy; 3uy; 4uy |])

        let! pooled = PooledBuffer.FromBuffer(source, fun size -> notified <- Some size)

        let destination = [| 0uy; 0uy; 0uy; 0uy |]

        do! (pooled :> IByteBuffer).Slice(1, 2UL).CopyToAsync(destination.AsMemory())

        destination |> should equal [| 2uy; 3uy; 0uy; 0uy |]
        notified |> should equal (Some 4)

        return!
            Assert.ThrowsAsync<InvalidOperationException>(fun () ->
                (pooled :> IByteBuffer).CopyToAsync(destination.AsMemory()).AsTask())
            |> Task.ignore<_>
    }

[<Test>]
let ``copies to pipe writer and notifies when consumed`` () =
    task {
        let mutable notified = None
        let source = MemoryByteSeq([| 5uy; 6uy; 7uy |]) :> IByteBuffer
        let! pooled = PooledBuffer.FromBuffer(source, fun size -> notified <- Some size)
        use output = new MemoryStream()
        let writer = PipeWriter.Create(output, StreamPipeWriterOptions(leaveOpen = true))

        let! flushResult = (pooled :> IByteBuffer).CopyToAsync(writer)
        writer.Complete()

        flushResult |> shouldEqual (FlushResult())
        output.ToArray() |> should equal [| 5uy; 6uy; 7uy |]
        notified |> should equal (Some 3)

        return!
            Assert.ThrowsAsync<InvalidOperationException>(fun () ->
                (pooled :> IByteBuffer).CopyToAsync(writer).AsTask())
            |> Task.ignore<_>
    }

[<Test>]
let ``rejects insufficient memory without consuming pooled buffer`` () =
    task {
        let mutable notified = None
        let source = MemoryByteSeq([| 1uy; 2uy; 3uy |]) :> IByteBuffer
        let! pooled = PooledBuffer.FromBuffer(source, fun size -> notified <- Some size)
        let buffer = pooled :> IByteBuffer

        let! _ = Assert.ThrowsAsync<ArgumentException>(fun () -> buffer.CopyToAsync([| 0uy |].AsMemory()).AsTask())

        notified |> should equal None

        let destination = Array.zeroCreate<byte> 3
        do! buffer.CopyToAsync(destination.AsMemory())

        destination |> should equal [| 1uy; 2uy; 3uy |]
        notified |> should equal (Some 3)
    }

[<Test>]
let ``rejects slices outside the pooled buffer`` () =
    task {
        let source = MemoryByteSeq([| 1uy; 2uy; 3uy; 4uy |]) :> IByteBuffer
        let! pooled = PooledBuffer.FromBuffer(source, ignore)
        let buffer = pooled :> IByteBuffer

        (fun () -> buffer.Slice(-1, 1UL) |> ignore)
        |> should throw typeof<ArgumentOutOfRangeException>

        (fun () -> buffer.Slice(2, 3UL) |> ignore)
        |> should throw typeof<ArgumentOutOfRangeException>
    }
