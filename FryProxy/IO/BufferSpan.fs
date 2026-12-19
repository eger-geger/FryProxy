namespace FryProxy.IO

open System
open System.IO
open System.IO.Pipelines
open System.Threading
open System.Threading.Tasks
open FryProxy
open FryProxy.Extension

/// Continuous bytes sequence of fixed length backed by buffer.
type BufferSpan
    (reader: PipeReader, size: uint64, start: int, length: uint64, completion: TaskCompletionSource, started: ref<bool>)
    =

    new(reader: PipeReader, size: uint64) = BufferSpan(reader, size, 0, size, TaskCompletionSource(), ref false)

    /// Indicates task completing upon consumption.
    member _.Consumed() = completion.Task

    interface IByteBuffer with
        member _.Size = length

        member this.Slice(start: int, length: uint64) =
            BufferSpan(reader, size, start, length, completion, started)

        member this.WriteAsync(stream: Stream) =
            if Interlocked.Exchange(started, true) then
                ValueTask.FromException(InvalidOperationException "Buffer is already being consumed.")
            else
                let copyTask =
                    task {
                        let! prefix = reader.DiscardAsync(uint64 start) |> ReadError.task

                        if prefix <> uint64 start then
                            raise (EndOfStreamException $"Discarded {prefix} bytes of {start} before EOF.")

                        let! copied = reader.CopyToAsync(length, stream)

                        if copied <> length then
                            raise (EndOfStreamException $"Copied {copied} bytes of {length} before EOF.")

                        let suffixSize = size - copied - prefix
                        let! suffix = reader.DiscardAsync suffixSize |> ReadError.task

                        if suffix <> suffixSize then
                            raise (EndOfStreamException $"Discarded {suffix} bytes of {suffixSize} before EOF.")

                        completion.SetResult()
                    }

                copyTask.GetAwaiter().OnCompleted(fun () -> completion.TrySetFromTask(copyTask) |> ignore)

                ValueTask(copyTask)

        member _.CopyToAsync(writer: PipeWriter) =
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
