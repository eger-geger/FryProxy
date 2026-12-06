namespace FryProxy.IO

open System
open System.IO
open System.IO.Pipelines
open System.Threading.Tasks
open Microsoft.FSharp.Core

#nowarn "3391"

exception BufferReadError of err: Exception

/// Allows reading stream in packets and exploring them along the way.
type ReadBuffer(mem: Memory<byte>, src: Stream) =
    let mutable pendingRange = struct (0, 0)
    let pipeReader = lazy PipeReader.Create(src, StreamPipeReaderOptions(leaveOpen = true))

    /// The stream being read
    member val Stream = src

    /// Persistent pipe reader for parser operations on this stream.
    member _.Reader = pipeReader.Value

    /// Create another buffered reader using the same memory buffer.
    member _.Share s = ReadBuffer(mem, s)

    /// <summary>
    /// Read-only view of pending bytes.
    /// </summary>
    member _.Pending: byte ReadOnlyMemory =
        match pendingRange with
        | l, r when l = r -> ReadOnlyMemory.Empty
        | l, r -> mem.Slice(l, r - l)

    /// Buffer capacity in bytes.
    member _.Capacity = mem.Length

    /// Number of pending bytes.
    member this.PendingSize = let struct (l, r) = pendingRange in r - l

    /// Move unread bytes to buffer start.
    member private _.Reset() =
        match pendingRange with
        | 0, _ -> ()
        | l, r when l = r -> pendingRange <- (0, 0)
        | l, r ->
            let s = r - l
            mem.Slice(l, s).CopyTo(mem)
            pendingRange <- 0, s

    /// Fill buffer to capacity reading from stream and return number of bytes read from stream.
    member this.Fill() =
        task {
            try
                match this.PendingSize with
                | size when size = mem.Length -> return 0
                | 0 ->
                    let! b = src.ReadAsync(mem)
                    pendingRange <- 0, b
                    return b
                | size ->
                    this.Reset()
                    let! b = src.ReadAsync(mem.Slice(size))
                    pendingRange <- 0, b + size
                    return b
            with err ->
                return raise (BufferReadError err)
        }

    /// Discard given number of initial buffered bytes.
    member this.Discard(n: int) =
        let struct (l, r) = pendingRange

        if n > r - l then
            ArgumentOutOfRangeException(nameof n, n, "Exceeds pending buffer size") |> raise
        else
            pendingRange <- l + n, r
            this.Reset()


    /// Fill the buffer from stream and return readonly view of its content.
    member this.Pick() =
        task {
            let! _ = this.Fill()
            return this.Pending
        }

module ReadBuffer =

    /// Consume and discard given number of bytes passing them through the function in batches.
    let copy (src: ReadBuffer) n (write: byte ReadOnlyMemory -> uint64 -> ValueTask) =
        let move (buff: byte ReadOnlyMemory) offset =
            let outBuff =
                if n > offset + uint64 buff.Length then
                    buff
                else
                    buff.Slice(0, n - offset |> int)

            if outBuff.IsEmpty then
                ValueTask.FromResult(offset)
            else
                task {
                    do! write outBuff offset
                    do src.Discard(outBuff.Length)
                    return offset + uint64 outBuff.Length
                }
                |> ValueTask<uint64>

        task {
            let! offset' = move src.Pending 0UL
            let mutable offset = offset'
            let mutable srcEOF = false

            while offset < n && not srcEOF do
                let! buff = src.Pick()
                let! offset' = move buff offset

                do
                    offset <- offset'
                    srcEOF <- buff.IsEmpty

            return offset
        }


    let copyToBuffer src (dst: byte Memory) =
        copy src (uint64 dst.Length)
        <| fun buff offset ->
            buff.CopyTo(dst.Slice(int offset))
            ValueTask.CompletedTask

    /// Write pending buffer to destination and proceed with copying remaining source.
    let copyToStream src n (dst: Stream) =
        copy src n <| fun buff _ -> dst.WriteAsync(buff)

    /// Discard given number of bytes from the stream without buffering them.
    /// Efficiently skips bytes by reusing the internal buffer in chunks,
    /// avoiding allocation of a temporary buffer proportional to n.
    let discard src (n: uint64) =
        copy src n (fun _ _ -> ValueTask.CompletedTask)
