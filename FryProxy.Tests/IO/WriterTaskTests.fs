module FryProxy.Tests.IO.WriterTaskTests

open System
open System.Buffers
open System.IO
open System.IO.Pipelines
open System.Text
open System.Threading.Tasks
open FryProxy.IO
open FsUnit
open NUnit.Framework

let utf8str (bytes: byte[]) = Encoding.UTF8.GetString bytes

let private write (text: string) (pw: PipeWriter) =
    let bytes = Encoding.UTF8.GetBytes text
    bytes.AsSpan().CopyTo(pw.GetSpan(bytes.Length))
    pw.Advance bytes.Length

let private encode (text: string) (writer: byte IBufferWriter) =
    let bytes = Encoding.UTF8.GetBytes text
    bytes.AsSpan().CopyTo(writer.GetSpan(bytes.Length))
    writer.Advance bytes.Length

[<Test>]
let ``ofEncoder runs the encoder before flushing its bytes`` () =
    task {
        use stream = new MemoryStream()
        let writer = PipeWriter.Create(stream, StreamPipeWriterOptions(leaveOpen = true))

        let! result = WriterTask.ofEncoder (write "hello") writer

        result |> should equal (FlushResult())
        stream.ToArray() |> utf8str |> should equal "hello"
        writer.Complete()
    }

[<Test>]
let ``pipe writer builder accepts buffer writer encoders`` () =
    task {
        use stream = new MemoryStream()
        let writer = PipeWriter.Create(stream, StreamPipeWriterOptions(leaveOpen = true))

        try
            let! bindResult = pipeWriter.Bind(encode "bind", fun () pw -> pw.FlushAsync()) writer
            bindResult |> should equal (FlushResult())
            stream.ToArray() |> utf8str |> should equal "bind"

            let! returnResult = pipeWriter.Return (encode "return") writer
            returnResult |> should equal (FlushResult())
            stream.ToArray() |> utf8str |> should equal "bindreturn"
        finally
            writer.Complete()
    }

[<Test>]
let ``bind awaits the writer and runs its binder`` () =
    task {
        use stream = new MemoryStream()
        let writer = PipeWriter.Create(stream, StreamPipeWriterOptions(leaveOpen = true))

        let firstFlush =
            TaskCompletionSource<FlushResult>(TaskCreationOptions.RunContinuationsAsynchronously)

        let first pw =
            write "first" pw
            ValueTask<FlushResult>(firstFlush.Task)

        let continuation pw =
            write "continuation" pw
            pw.FlushAsync()

        let bound = WriterTask.bind first (fun () -> continuation)

        let running = bound writer

        firstFlush.SetResult(FlushResult())
        let! result = running

        stream.ToArray() |> utf8str |> should equal "firstcontinuation"
        result |> should equal (FlushResult())
        writer.Complete()
    }

[<Test>]
let ``bind skips its binder when the writer is canceled`` () =
    task {
        let pipe = Pipe()
        let writer = pipe.Writer

        let first pw =
            write "first" pw
            pw.CancelPendingFlush()
            pw.FlushAsync()

        let bound =
            WriterTask.bind first (fun () ->
                fun pw ->
                    write "binder" pw
                    pw.FlushAsync())

        let! result = bound writer

        result |> should equal (FlushResult(true, false))

        let! readResult = pipe.Reader.ReadAsync()
        readResult.Buffer.ToArray() |> utf8str |> should equal "first"
        pipe.Reader.AdvanceTo(readResult.Buffer.End)

        writer.Complete()
        pipe.Reader.Complete()
    }

[<Test>]
let ``bind skips its binder when the reader is completed`` () =
    task {
        let pipe = Pipe()
        let writer = pipe.Writer
        let reader = pipe.Reader

        let continueAfterRead =
            TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

        let first pw =
            write "first" pw

            ValueTask<FlushResult>(
                task {
                    let! _ = pw.FlushAsync()
                    do! continueAfterRead.Task
                    return! pw.FlushAsync()
                }
            )

        let bound =
            WriterTask.bind first (fun () -> invalidOp "The binder must not run after reader completion.")

        let running = bound writer

        let! readResult = reader.ReadAsync()
        reader.Complete()
        continueAfterRead.SetResult()

        let! result = running

        readResult.Buffer.ToArray() |> utf8str |> should equal "first"
        result |> should equal (FlushResult(false, true))
        writer.Complete()
    }

[<Test>]
let ``iter awaits each body before running the next`` () =
    task {
        use stream = new MemoryStream()
        let writer = PipeWriter.Create(stream, StreamPipeWriterOptions(leaveOpen = true))

        let firstFlush =
            TaskCompletionSource<FlushResult>(TaskCreationOptions.RunContinuationsAsynchronously)

        let body item pw =
            match item with
            | 1 ->
                write "first" pw
                ValueTask<FlushResult>(firstFlush.Task)
            | 2 ->
                write "second" pw
                pw.FlushAsync()
            | _ ->
                write "third" pw
                pw.FlushAsync()

        let running = WriterTask.iter [ 1; 2; 3 ] body writer

        stream.ToArray() |> should equal Array.empty

        firstFlush.SetResult(FlushResult())
        let! result = running

        stream.ToArray() |> utf8str |> should equal "firstsecondthird"
        result |> should equal (FlushResult())
        writer.Complete()
    }

[<Test>]
let ``iter stops after cancellation`` () =
    task {
        let pipe = Pipe()
        let writer = pipe.Writer

        let body item pw =
            write (string item) pw

            if item = 1 then
                pw.CancelPendingFlush()
                pw.FlushAsync()
            else
                pw.FlushAsync()

        let! result = WriterTask.iter [ 1; 2 ] body writer

        result |> should equal (FlushResult(true, false))

        let! read = pipe.Reader.ReadAsync()
        read.Buffer.ToArray() |> utf8str |> should equal "1"
        pipe.Reader.AdvanceTo(read.Buffer.End)

        writer.Complete()
        pipe.Reader.Complete()
    }

[<Test>]
let ``iter stops after reader completion`` () =
    task {
        let pipe = Pipe()
        let writer = pipe.Writer
        let reader = pipe.Reader

        let continueAfterRead =
            TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

        let body item pw =
            if item = 1 then
                write "first" pw

                ValueTask<FlushResult>(
                    task {
                        let! _ = pw.FlushAsync()
                        do! continueAfterRead.Task
                        return! pw.FlushAsync()
                    }
                )
            else
                invalidOp "Iteration must stop after reader completion."

        let running = WriterTask.iter [ 1; 2 ] body writer

        let! read = reader.ReadAsync()
        reader.Complete()
        continueAfterRead.SetResult()

        let! result = running

        read.Buffer.ToArray() |> utf8str |> should equal "first"
        result |> should equal (FlushResult(false, true))
        writer.Complete()
    }

[<Test>]
let ``iter returns a normal flush result for an empty sequence`` () =
    task {
        use stream = new MemoryStream()
        let writer = PipeWriter.Create(stream, StreamPipeWriterOptions(leaveOpen = true))

        let! result =
            WriterTask.iter Seq.empty (fun _ _ -> invalidOp "Iteration must stop after reader completion.") writer

        result |> should equal (FlushResult())
        writer.Complete()
    }
