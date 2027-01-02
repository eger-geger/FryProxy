module FryProxy.Tests.IO.PooledByteSourceTests

open System
open System.IO
open System.IO.Pipelines
open System.Text.RegularExpressions
open System.Threading.Tasks
open FryProxy.Extension
open FryProxy.IO
open FsUnit
open FsUnitTyped
open NUnit.Framework

[<Test>]
let ``copies sliced bytes to memory and notifies with full buffer size`` () =
    task {
        let notifications = ResizeArray<int>()
        let source = MemoryByteSource([| 1uy; 2uy; 3uy; 4uy |])

        let! pooled =
            PooledByteSource.FromBuffer(source, notifications.Add)
            |> ValueTask.map (fun s -> s :> IByteSource)

        let destination = Memory [| 0uy; 0uy; 0uy; 0uy |]

        do! pooled.Slice(1, 2UL).CopyToMemoryAsync(destination)

        destination.ToArray() |> should equal [| 2uy; 3uy; 0uy; 0uy |]
        notifications |> Seq.toList |> should equal [ 4 ]

        let copyTask () =
            pooled.CopyToMemoryAsync(destination).AsTask()

        return! Assert.ThrowsAsync<InvalidOperationException>(copyTask) |> Task.ignore<_>
    }

[<Test>]
let ``copies to pipe writer and notifies when consumed`` () =
    task {
        let notifications = ResizeArray<int>()
        let source = MemoryByteSource([| 5uy; 6uy; 7uy |])

        let! pooled =
            PooledByteSource.FromBuffer(source, notifications.Add)
            |> ValueTask.map (fun s -> s :> IByteSource)

        use output = new MemoryStream()
        let writer = PipeWriter.Create(output, StreamPipeWriterOptions(leaveOpen = true))

        let! flushResult = pooled.CopyToPipeAsync(writer)
        writer.Complete()

        flushResult |> shouldEqual (FlushResult())
        output.ToArray() |> should equal [| 5uy; 6uy; 7uy |]
        notifications |> Seq.toList |> should equal [ 3 ]

        let copyTask () : Task = pooled.CopyToPipeAsync(writer).AsTask()

        return! Assert.ThrowsAsync<InvalidOperationException>(copyTask) |> Task.ignore<_>
    }

[<Test>]
let ``discarding pooled bytes notifies and consumes the source`` () =
    task {
        let notifications = ResizeArray<int>()
        let source = MemoryByteSource([| 1uy; 2uy; 3uy; 4uy |])

        let! pooled =
            PooledByteSource.FromBuffer(source, notifications.Add)
            |> ValueTask.map (fun s -> s :> IByteSource)

        do! pooled.Slice(1, 2UL).DiscardAsync()

        notifications |> Seq.toList |> should equal [ 4 ]

        let dest = (Array.zeroCreate<byte> 4).AsMemory()
        let copyTask () = pooled.CopyToMemoryAsync(dest).AsTask()

        return! Assert.ThrowsAsync<InvalidOperationException>(copyTask) |> Task.ignore<_>
    }

[<Test>]
let ``rejects insufficient memory without consuming pooled buffer`` () =
    task {
        let notifications = ResizeArray<int>()
        let source = MemoryByteSource([| 1uy; 2uy; 3uy |]) :> IByteSource
        let! pooled = PooledByteSource.FromBuffer(source, notifications.Add)
        let buffer = pooled :> IByteSource

        let copyTask () =
            buffer.CopyToMemoryAsync([| 0uy |].AsMemory()).AsTask()

        do! Assert.ThrowsAsync<ArgumentException>(copyTask) |> Task.ignore<_>

        notifications |> Seq.toArray |> should equal [||]

        let destination = Array.zeroCreate<byte> 3
        do! buffer.CopyToMemoryAsync(destination.AsMemory())

        destination |> should equal [| 1uy; 2uy; 3uy |]
        notifications |> Seq.toList |> should equal [ 3 ]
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
