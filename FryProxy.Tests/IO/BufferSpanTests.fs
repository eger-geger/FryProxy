module FryProxy.Tests.IO.BufferSpanTests

open System
open System.Buffers
open System.IO
open System.IO.Pipelines
open FryProxy.IO
open FsUnit
open FsUnitTyped
open NUnit.Framework

let createPipe (bytes: byte array) =
    let pipe = Pipe()
    do pipe.Writer.Write(bytes)
    do pipe.Writer.Complete()
    pipe

[<Test>]
let ``consumes all bytes and copies the selected span to memory`` () =
    task {
        let pipe = createPipe [| 1uy; 2uy; 3uy; 4uy |]
        let buffer = BufferSpan(pipe.Reader, 4UL)
        let destination = [| 0uy; 0uy; 0uy; 0uy |]

        do! (buffer :> IByteBuffer).Slice(1, 2UL).CopyToAsync(destination.AsMemory())

        destination |> should equal [| 2uy; 3uy; 0uy; 0uy |]
        buffer.Consumed().IsCompleted |> shouldEqual true
        pipe.Reader.Complete()
    }

[<Test>]
let ``consumes all bytes and when copying to writer`` () =
    task {
        use output = new MemoryStream()
        let pipe = createPipe [| 1uy; 2uy; 3uy; 4uy |]
        let buffer = BufferSpan(pipe.Reader, 4UL)

        let writer = PipeWriter.Create(output, StreamPipeWriterOptions(leaveOpen = true))

        let! flushResult = (buffer :> IByteBuffer).Slice(1, 2UL).CopyToAsync writer

        flushResult |> shouldEqual (FlushResult())
        output.ToArray() |> should equal [| 2uy; 3uy |]
        buffer.Consumed().IsCompleted |> shouldEqual true
    }

[<Test>]
let ``empty reader buffer flushes pending bytes`` () =
    task {
        let pipe = createPipe [||]
        use output = new MemoryStream()
        let buffer = BufferSpan(pipe.Reader, 0UL)

        let writer = PipeWriter.Create(output, StreamPipeWriterOptions(leaveOpen = true))

        let pending = writer.GetMemory(1)
        pending.Span[0] <- 0x20uy
        writer.Advance(1)

        let! flushResult = (buffer :> IByteBuffer).CopyToAsync writer

        flushResult |> shouldEqual (FlushResult())
        output.ToArray() |> should equal [| 0x20uy |]
        buffer.Consumed().IsCompleted |> shouldEqual true
    }
