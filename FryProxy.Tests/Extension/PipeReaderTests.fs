module FryProxy.Tests.Extension.PipeReaderTests

open System
open System.Buffers
open System.IO
open System.IO.Pipelines
open FryProxy.Extension
open FsUnit
open NUnit.Framework

[<Test>]
let ``discard consumes requested bytes and preserves the remainder`` () =
    task {
        let pipe = Pipe()
        let source = [| 1uy; 2uy; 3uy; 4uy |]
        let! _ = pipe.Writer.WriteAsync(source.AsMemory())
        pipe.Writer.Complete()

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
        let pipe = Pipe()
        let! _ = pipe.Writer.WriteAsync([| 1uy; 2uy |].AsMemory())
        pipe.Writer.Complete()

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
        let pipe = Pipe()
        let source = [| 1uy; 2uy; 3uy; 4uy |]
        let! _ = pipe.Writer.WriteAsync(source.AsMemory())
        pipe.Writer.Complete()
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
        let pipe = Pipe()
        let! _ = pipe.Writer.WriteAsync([| 1uy; 2uy |].AsMemory())
        pipe.Writer.Complete()
        use destination = new MemoryStream()

        let! copied = pipe.Reader.CopyToAsync(3UL, destination)

        copied |> should equal 2UL
        destination.ToArray() |> should equal [| 1uy; 2uy |]

        pipe.Reader.Complete()
    }

[<Test>]
let ``copy preserves bytes when destination write fails`` () =
    task {
        let pipe = Pipe()
        let source = [| 1uy; 2uy; 3uy |]
        let! _ = pipe.Writer.WriteAsync(source.AsMemory())
        pipe.Writer.Complete()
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
        remaining |> should equal source

        pipe.Reader.Complete()
    }
