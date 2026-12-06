[<AutoOpen>]
module FryProxy.Extension.PipeReaderExtensions

open System
open System.IO
open System.IO.Pipelines
open System.Threading.Tasks
open FryProxy.IO

type PipeReader with

    member reader.ReadBufferedAsync() =
        task {
            try
                return! reader.ReadAsync()
            with err ->
                return raise (BufferReadError err)
        }
        |> ValueTask<ReadResult>

    member reader.ReadAtLeastBufferedAsync(minimumSize: int) =
        task {
            try
                return! reader.ReadAtLeastAsync(minimumSize)
            with err ->
                return raise (BufferReadError err)
        }
        |> ValueTask<ReadResult>

    /// Discard up to the requested number of bytes, returning the number discarded.
    member reader.DiscardAsync(n: uint64) =
        task {
            let mutable remaining = n
            let mutable completed = false

            while remaining > 0UL && not completed do
                let! result = reader.ReadBufferedAsync()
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

    /// Copy up to the requested number of bytes to a stream, returning the number copied.
    member reader.CopyToAsync(n: uint64, stream: Stream) =
        task {
            let mutable remaining = n
            let mutable completed = false

            while remaining > 0UL && not completed do
                let! result = reader.ReadBufferedAsync()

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
