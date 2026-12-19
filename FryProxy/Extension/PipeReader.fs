[<AutoOpen>]
module FryProxy.Extension.PipeReaderExtensions

open System
open System.Buffers
open System.IO
open System.IO.Pipelines
open System.Threading.Tasks
open FryProxy

let private copySequenceAsync
    (seq: byte ReadOnlySequence)
    (writer: PipeWriter)
    : struct (int64 * FlushResult) ValueTask =
    if seq.IsEmpty then
        writer.FlushAsync() |> ValueTask.map (fun r -> struct (0L, r))
    else
        ValueTask.ofTask
        <| task {
            let mutable copied = 0L
            let mutable result = FlushResult()
            let mutable segments = seq.GetEnumerator()

            while segments.MoveNext() && not (result.IsCanceled || result.IsCompleted) do
                if segments.Current.Length > 0 then
                    let! res = writer.WriteAsync(segments.Current)
                    copied <- copied + int64 segments.Current.Length
                    result <- res

            return struct (copied, result)
        }

type PipeReader with

    /// Discard up to the requested number of bytes, returning the number discarded.
    member reader.DiscardAsync(n: uint64) =
        task {
            let mutable remaining = n
            let mutable completed = false

            while remaining > 0UL && not completed do
                let! result = reader.ReadAsync()
                let buffer = result.Buffer

                if result.IsCanceled then
                    reader.AdvanceTo(buffer.Start, buffer.End)
                    raise (OperationCanceledException($"Discard {n - remaining} bytes of {n} before cancellation."))

                let available = uint64 buffer.Length
                let discarded = min remaining available
                let consumed = buffer.GetPosition(int64 discarded)
                let examined = if discarded < available then consumed else buffer.End

                reader.AdvanceTo(consumed, examined)
                remaining <- remaining - discarded
                completed <- result.IsCompleted

            return n - remaining
        }

type PipeReader with

    /// Copy up to the requested number of bytes to a stream, returning the number copied.
    member reader.CopyToAsync(n: uint64, stream: Stream) =
        task {
            let mutable remaining = n
            let mutable completed = false

            while remaining > 0UL && not completed do
                let! result = reader.ReadAsync() |> ReadError.valueTask

                let buffer = result.Buffer

                if result.IsCanceled then
                    do reader.AdvanceTo(buffer.Start, buffer.End)
                    raise (OperationCanceledException($"Copied {n - remaining} bytes of {n} before cancellation."))

                let count = min remaining (uint64 buffer.Length)
                completed <- result.IsCompleted
                let mutable copied = 0L

                try
                    let mutable segments = buffer.Slice(0L, int64 count).GetEnumerator()

                    while segments.MoveNext() do
                        if segments.Current.Length > 0 then
                            do! stream.WriteAsync(segments.Current)
                            copied <- copied + int64 segments.Current.Length
                finally
                    reader.AdvanceTo(buffer.GetPosition(copied))

                remaining <- remaining - uint64 copied

            return n - remaining
        }

    /// Copy up to the requested number of bytes to a pipe writer, returning the number copied and its flush result.
    /// Not all bytes are copied when reader or writer is cancelled or terminated.
    member reader.CopyToAsync(n: uint64, writer: PipeWriter) : struct (uint64 * FlushResult) ValueTask =
        if n = 0UL then
            writer.WriteAsync(ReadOnlyMemory.Empty)
            |> ValueTask.map (fun r -> struct (0UL, r))
        else
            ValueTask.ofTask
            <| task {
                let mutable remaining = n
                let mutable lastRead = ReadResult()
                let mutable lastWrite = FlushResult()

                while remaining > 0UL
                      && not (
                          lastRead.IsCompleted
                          || lastRead.IsCanceled
                          || lastWrite.IsCanceled
                          || lastWrite.IsCompleted
                      ) do
                    let! read = reader.ReadAsync() |> ReadError.valueTask
                    lastRead <- read

                    let buffer = read.Buffer
                    let count = min remaining (uint64 buffer.Length)
                    let copied = buffer.Slice(buffer.Start, int64 count)

                    let mutable acknowledged = buffer.Start

                    try
                        let! copied, write = copySequenceAsync copied writer
                        lastWrite <- write
                        remaining <- remaining - uint64 copied
                        acknowledged <- buffer.GetPosition(copied)
                    finally
                        reader.AdvanceTo(acknowledged)

                return n - remaining, lastWrite
            }
