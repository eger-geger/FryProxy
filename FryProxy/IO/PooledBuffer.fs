namespace FryProxy.IO

open System
open System.Buffers
open System.IO.Pipelines
open System.Threading
open System.Threading.Tasks
open FryProxy.Extension
open FryProxy.Lib

/// A single-consumer byte buffer backed by pooled memory.
/// Copying this buffer or one of its slices disposes the pooled memory and signals completion.
type PooledBuffer
    (
        ownedMemory: byte IMemoryOwner,
        size: int,
        sliceStart: int,
        sliceLength: int,
        notifyCompletion: int -> unit,
        started: bool ref
    ) =

    static member FromBuffer(source: IByteBuffer, notifyCompletion) =
        if source.Size > uint64 Int32.MaxValue then
            ValueTask.FromException<_>(ArgumentOutOfRangeException("size"))
        else
            ValueTask.ofTask
            <| task {
                let owner = MemoryPool.Shared.Rent(int source.Size)

                try
                    do! source.CopyToAsync(owner.Memory)
                with err ->
                    do owner.Dispose()
                    do err.Rethrow()

                return PooledBuffer(owner, int source.Size, 0, int source.Size, notifyCompletion, ref false)
            }

    interface IByteBuffer with

        member this.CopyToAsync(destination: byte Memory) : ValueTask =
            if destination.Length < sliceLength then
                ValueTask.FromException(ArgumentException("Insufficient destination size", nameof destination))
            elif Interlocked.Exchange(started, true) then
                ValueTask.FromException(InvalidOperationException "Buffer is already being consumed.")
            else
                use scope = DisposableStack.Empty()
                do ignore <| scope.Add ownedMemory
                do scope.Add(fun () -> notifyCompletion size)

                try
                    do ownedMemory.Memory.Slice(sliceStart, sliceLength).CopyTo(destination)
                    ValueTask.CompletedTask
                with err ->
                    ValueTask.FromException(err)


        member _.CopyToAsync(writer: PipeWriter) =
            if Interlocked.Exchange(started, true) then
                ValueTask.FromException<_>(InvalidOperationException "Buffer is already being consumed.")
            else
                ValueTask.ofTask
                <| task {
                    try
                        return! writer.WriteAsync(ownedMemory.Memory.Slice(sliceStart, sliceLength))
                    finally
                        do ownedMemory.Dispose()
                        do notifyCompletion size
                }

        member _.Size = uint64 sliceLength

        member this.Slice(start, length) =
            let checkedStart =
                if start < 0 || start >= sliceLength then
                    raise (ArgumentOutOfRangeException("start"))
                else
                    start

            let checkedLength =
                if int length > (sliceLength - checkedStart) then
                    raise (ArgumentOutOfRangeException("length"))
                else
                    int length

            PooledBuffer(ownedMemory, size, sliceStart + checkedStart, checkedLength, notifyCompletion, started)
