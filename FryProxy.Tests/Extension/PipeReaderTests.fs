module FryProxy.Tests.Extension.PipeReaderTests

open System
open System.Buffers
open System.IO
open System.IO.Pipelines
open FryProxy.Extension
open FsUnit
open FsUnitTyped
open NUnit.Framework

let private sourceBytes = [| 1uy; 2uy; 3uy |]

let private createPipe (bytes: byte[]) =
    let pipe = Pipe()
    pipe.Writer.Write(bytes)
    pipe.Writer.Complete()
    pipe

[<Test>]
let ``discard consumes requested bytes and preserves the remainder`` () =
    task {
        let pipe = createPipe [| 1uy; 2uy; 3uy; 4uy |]

        let! discarded = pipe.Reader.DiscardAsync 2UL
        discarded |> should equal 2UL

        let! result = pipe.Reader.ReadAsync()
        let remainder = result.Buffer.ToArray()
        pipe.Reader.AdvanceTo(result.Buffer.End)
        remainder |> should equal [| 3uy; 4uy |]

        pipe.Reader.Complete()
    }

[<Test>]
let ``discard returns bytes available before EOF`` () =
    task {
        let pipe = createPipe [| 1uy; 2uy |]

        let! discarded = pipe.Reader.DiscardAsync 3UL
        discarded |> should equal 2UL

        pipe.Reader.Complete()
    }

[<Test>]
let ``discard advances a canceled read before throwing`` () =
    task {
        let pipe = Pipe()
        pipe.Reader.CancelPendingRead()

        let mutable canceled = false

        try
            let! _ = pipe.Reader.DiscardAsync 1UL
            ()
        with :? OperationCanceledException ->
            canceled <- true

        canceled |> should equal true

        pipe.Writer.Complete()
        let! result = pipe.Reader.ReadAsync()
        result.IsCompleted |> should equal true
        pipe.Reader.AdvanceTo(result.Buffer.End)
        pipe.Reader.Complete()
    }

[<Test>]
let ``copy copies only requested bytes and preserves the remainder`` () =
    task {
        let pipe = createPipe [| 1uy; 2uy; 3uy; 4uy |]
        use destination = new MemoryStream()

        let! copied = pipe.Reader.CopyToAsync(2UL, destination)

        copied |> should equal 2UL
        destination.ToArray() |> should equal [| 1uy; 2uy |]

        let! result = pipe.Reader.ReadAsync()
        let remainder = result.Buffer.ToArray()
        pipe.Reader.AdvanceTo(result.Buffer.End)
        remainder |> should equal [| 3uy; 4uy |]

        pipe.Reader.Complete()
    }

[<Test>]
let ``copy returns bytes copied before EOF`` () =
    task {
        let pipe = createPipe [| 1uy; 2uy |]
        use destination = new MemoryStream()

        let! copied = pipe.Reader.CopyToAsync(3UL, destination)

        copied |> should equal 2UL
        destination.ToArray() |> should equal [| 1uy; 2uy |]

        pipe.Reader.Complete()
    }

[<Test>]
let ``writer copy writes requested bytes and preserves the remainder`` () =
    task {
        let src = createPipe sourceBytes

        let dst = Pipe()

        let! copied, flushResult = src.Reader.CopyToAsync(2UL, dst.Writer)

        copied |> should equal 2UL
        flushResult |> shouldEqual <| FlushResult()

        let! dstResult = dst.Reader.ReadAsync()
        dstResult.Buffer.ToArray() |> should equal [| 1uy; 2uy |]
        dst.Reader.AdvanceTo(dstResult.Buffer.End)

        let! srcResult = src.Reader.ReadAsync()
        srcResult.Buffer.ToArray() |> should equal [| 3uy |]
    }

[<Test>]
let ``reader keeps unprocessed bytes when writer is cancelled while copying`` () =
    task {
        let src = createPipe [| 1uy; 2uy; 3uy; 4uy |]

        let dst = Pipe()
        dst.Writer.CancelPendingFlush()

        let! copied, flushResult = src.Reader.CopyToAsync(2UL, dst.Writer)

        copied |> should equal 2UL
        flushResult |> should equal (FlushResult(true, false))

        let! result = src.Reader.ReadAsync()
        result.Buffer.ToArray() |> should equal [| 3uy; 4uy |]
    }

[<Test>]
let ``reader keeps unprocessed bytes when writer fails`` () =
    task {
        let src = createPipe sourceBytes

        let dst = Pipe()
        dst.Writer.Complete()

        let mutable failed = false

        try
            let! _ = src.Reader.CopyToAsync(2UL, dst.Writer)
            ()
        with :? InvalidOperationException ->
            failed <- true
        
        failed |> should equal true

        let! result = src.Reader.ReadAsync()
        result.Buffer.ToArray() |> should equal sourceBytes
        src.Reader.AdvanceTo(result.Buffer.End)
    }

[<Test>]
let ``reader keeps unprocessed bytes when writer completes`` () =
    task {
        let src = createPipe sourceBytes

        let dst = Pipe()
        dst.Reader.Complete()

        let! copied, flushResult = src.Reader.CopyToAsync(2UL, dst.Writer)

        copied |> should equal 2UL
        flushResult |> should equal (FlushResult(false, true))

        let! readResult = src.Reader.ReadAsync()
        readResult.Buffer.ToArray() |> should equal [| 3uy |]
    }

[<Test>]
let ``copy preserves bytes when destination write fails`` () =
    task {
        let pipe = createPipe sourceBytes
        let destination = new MemoryStream()
        destination.Dispose()

        let mutable failed = false

        try
            let! _ = pipe.Reader.CopyToAsync(2UL, destination)
            ()
        with :? ObjectDisposedException ->
            failed <- true

        failed |> should equal true

        let! result = pipe.Reader.ReadAsync()
        let remaining = result.Buffer.ToArray()
        pipe.Reader.AdvanceTo(result.Buffer.End)
        remaining |> should equal sourceBytes

        pipe.Reader.Complete()
    }
