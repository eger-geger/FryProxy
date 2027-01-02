namespace FryProxy.IO

open System
open System.Buffers
open System.IO
open System.IO.Pipelines
open System.Threading
open System.Threading.Tasks
open FryProxy
open FryProxy.Extension

/// A fixed-length byte source backed by a pipe reader.
type PipeByteSource
    (reader: PipeReader, size: uint64, start: int, length: uint64, completion: TaskCompletionSource, started: bool ref)
    =

    new(reader: PipeReader, size: uint64) = PipeByteSource(reader, size, 0, size, TaskCompletionSource(), ref false)

    /// Indicates task completing upon consumption.
    member _.Consumed() = completion.Task

    interface IByteSource with
        member _.Size = length

        member _.Slice(start: int, length: uint64) =
            PipeByteSource(reader, size, start, length, completion, started)

        member _.CopyToMemoryAsync(destination: byte Memory) : ValueTask =
            if uint64 destination.Length < length then
                ValueTask.FromException(ArgumentException("Insufficient destination size", nameof destination))
            elif Interlocked.Exchange(started, true) then
                ValueTask.FromException(InvalidOperationException "Buffer is already being consumed.")
            else
                let copyTask =
                    task {
                        let! prefix = reader.DiscardAsync(uint64 start) |> ReadError.task

                        if prefix <> uint64 start then
                            raise (EndOfStreamException $"Discarded {prefix} bytes of {start} before EOF.")

                        let mutable remaining = length
                        let mutable completed = false
                        let mutable copied = 0UL

                        while remaining > 0UL && not completed do
                            let! result = reader.ReadAsync() |> ReadError.valueTask
                            let buffer = result.Buffer

                            if result.IsCanceled then
                                reader.AdvanceTo(buffer.Start, buffer.End)

                                $"Copied {copied} bytes of {length} before cancellation."
                                |> OperationCanceledException
                                |> raise

                            completed <- result.IsCompleted
                            let count = min remaining (uint64 buffer.Length)
                            let mutable copiedFromRead = 0L

                            try
                                buffer.Slice(0L, int64 count).CopyTo(destination.Span.Slice(int copied, int count))
                                copiedFromRead <- int64 count
                            finally
                                reader.AdvanceTo(buffer.GetPosition(copiedFromRead))

                            copied <- copied + uint64 copiedFromRead
                            remaining <- remaining - uint64 copiedFromRead

                        if copied <> length then
                            raise (EndOfStreamException $"Copied {copied} bytes of {length} before EOF.")

                        let suffixSize = size - copied - prefix
                        let! suffix = reader.DiscardAsync suffixSize |> ReadError.task

                        if suffix <> suffixSize then
                            raise (EndOfStreamException $"Discarded {suffix} bytes of {suffixSize} before EOF.")

                        completion.SetResult()
                    }

                copyTask.GetAwaiter().OnCompleted(fun () -> ignore <| completion.TrySetFromTask(copyTask))

                ValueTask(copyTask)

        member _.DiscardAsync() =
            if Interlocked.Exchange(started, true) then
                ValueTask.FromException(InvalidOperationException "Buffer is already being consumed.")
            else
                let discardTask =
                    task {
                        let! discarded = reader.DiscardAsync size |> ReadError.task

                        if discarded <> size then
                            raise (EndOfStreamException $"Discarded {discarded} bytes of {size} before EOF.")

                        completion.SetResult()
                    }

                discardTask.GetAwaiter().OnCompleted(fun () -> ignore <| completion.TrySetFromTask(discardTask))

                ValueTask(discardTask)

        member _.CopyToPipeAsync(writer: PipeWriter) =
            if Interlocked.Exchange(started, true) then
                ValueTask.FromException<_>(InvalidOperationException "Buffer is already being consumed.")
            else
                let copyTask =
                    task {
                        let! prefix = reader.DiscardAsync(uint64 start) |> ReadError.task

                        if prefix <> uint64 start then
                            raise (EndOfStreamException $"Discarded {prefix} bytes of {start} before EOF.")

                        let! copied, flushResult = reader.CopyToAsync(length, writer)

                        if flushResult.IsCanceled then
                            do ignore <| completion.TrySetCanceled()
                        elif flushResult.IsCompleted then
                            raise (IOException "Destination writer completed before the buffer was consumed.")
                        else
                            if copied <> length then
                                raise (EndOfStreamException $"Copied {copied} bytes of {length} before EOF.")

                            let suffixSize = size - copied - prefix
                            let! suffix = reader.DiscardAsync suffixSize |> ReadError.task

                            if suffix <> suffixSize then
                                raise (EndOfStreamException $"Discarded {suffix} bytes of {suffixSize} before EOF.")

                            completion.SetResult()

                        return flushResult
                    }

                copyTask.GetAwaiter().OnCompleted(fun () -> ignore <| completion.TrySetFromTask(copyTask))

                ValueTask.ofTask copyTask



    interface IConsumable with
        member _.Consumed = completion.Task |> ValueTask
