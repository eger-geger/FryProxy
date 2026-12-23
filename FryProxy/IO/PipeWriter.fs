namespace FryProxy.IO

open System.IO.Pipelines
open System.Threading.Tasks

/// An operation that writes to a pipe writer and returns the result of its flush.
type WriterTask = PipeWriter -> FlushResult ValueTask

module WriterTask =
    
    /// Executed encoding function on a temporary buffer and returns the result. Intended mainly for testing.
    let inline encode (encoder: PipeWriter -> unit) =
        task {
            use stream = new System.IO.MemoryStream()
            let writer = PipeWriter.Create(stream)

            try
                do encoder writer
                let! _ = writer.FlushAsync()
                ()
            finally
                do writer.Complete()

            return stream.ToArray()
        }


    /// Runs a synchronous encoder and flushes the bytes it staged in the pipe writer.
    let inline ofEncoder ([<InlineIfLambda>] encode: PipeWriter -> unit) (pw: PipeWriter) =
        encode pw
        pw.FlushAsync()

    /// Runs a writer task, then runs the binder unless its flush result is canceled or completed.
    let inline bind
        ([<InlineIfLambda>] writer: WriterTask)
        ([<InlineIfLambda>] binder: unit -> WriterTask)
        (pw: PipeWriter)
        =
        writer pw
        |> ValueTask.bind (fun result ->
            if result.IsCanceled || result.IsCompleted then
                ValueTask.FromResult result
            else
                binder () pw)

    /// Runs the body for each sequence item in order, stopping when a flush is canceled or completed.
    let inline iter (sequence: seq<'T>) ([<InlineIfLambda>] body: 'T -> WriterTask) (pw: PipeWriter) =
        ValueTask.ofTask
        <| task {
            use enumerator = sequence.GetEnumerator()
            let mutable result = FlushResult()

            while not (result.IsCanceled || result.IsCompleted) && enumerator.MoveNext() do
                let! next = body enumerator.Current pw
                result <- next

            return result
        }

/// Pipe writer serialization expression builder.
type PipeWriterBuilder() =

    member inline _.Bind([<InlineIfLambda>] writer, [<InlineIfLambda>] binder) = WriterTask.bind writer binder

    member inline this.Bind([<InlineIfLambda>] writer: PipeWriter -> unit, [<InlineIfLambda>] binder) =
        let writerTask pw =
            writer pw
            ValueTask.FromResult <| FlushResult()

        WriterTask.bind writerTask binder

    member inline _.ReturnFrom writer : WriterTask = writer

    member inline _.Return bytes : WriterTask = fun pw -> pw.WriteAsync bytes

    member inline _.Return(writer: PipeWriter -> unit) : WriterTask = WriterTask.ofEncoder writer

    member inline _.For(sequence: seq<'T>, [<InlineIfLambda>] body: 'T -> WriterTask) = WriterTask.iter sequence body

    member inline _.Zero () (_: PipeWriter) = FlushResult()

[<AutoOpen>]
module Global =

    let pipeWriter = PipeWriterBuilder()
