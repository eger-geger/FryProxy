namespace FryProxy.IO

open System
open System.IO
open System.IO.Pipelines
open System.Threading.Tasks

/// Readonly sequence of bytes.
type IByteBuffer =

    /// Number of bytes.
    abstract Size: uint64

    /// Slice a buffer to copy only a part of it.
    abstract Slice: start: int * length: uint64 -> IByteBuffer

    /// Asynchronously copy bytes to memory.
    abstract CopyToAsync: byte Memory -> ValueTask

    /// Asynchronously copy bytes to a pipe writer.
    abstract CopyToAsync: PipeWriter -> ValueTask<FlushResult>

[<AutoOpen>]
module ByteBufferExtensions =

    type IByteBuffer with

        /// Asynchronously read bytes from a buffer.
        member this.ReadAsync() =
            task {
                use buffer = new MemoryStream()
                let writer = PipeWriter.Create(buffer)
                let! _ = this.CopyToAsync(writer)
                writer.Complete()
                return buffer.ToArray()
            }

        /// Copy all bytes from the buffer to the stream using throw-away pipe writer.
        member this.CopyToAsync(stream: Stream) =
            task {
                let writer = PipeWriter.Create(stream, StreamPipeWriterOptions(leaveOpen = true))
                let! _ = this.CopyToAsync(writer)
                writer.Complete()
            }

/// Readonly bytes stored in memory.
[<Struct; CustomEquality; CustomComparison>]
type MemoryByteSeq(mem: byte ReadOnlyMemory) =

    member _.Memory = mem

    static member Empty = MemoryByteSeq(ReadOnlyMemory.Empty)

    override _.Equals(obj) =
        match obj with
        | :? MemoryByteSeq as bs -> mem.Span.SequenceEqual(bs.Memory.Span)
        | _ -> false

    override _.GetHashCode() =
        mem.Slice(0, min 10 mem.Length).ToArray()
        |> Array.fold (fun a b -> HashCode.Combine(a, int b)) mem.Length

    interface IComparable with
        member this.CompareTo(obj) =
            match obj with
            | :? MemoryByteSeq as bs -> mem.Span.SequenceCompareTo(bs.Memory.Span)
            | _ -> invalidArg (nameof obj) $"{obj} is not {typeof<MemoryByteSeq>}"

    interface IByteBuffer with
        member _.Size = uint64 mem.Length

        member _.Slice(start, length) =
            MemoryByteSeq(mem.Slice(start, int length))

        member _.CopyToAsync(writer: PipeWriter) = writer.WriteAsync(mem)

        member this.CopyToAsync(destination: byte Memory) : ValueTask =
            if destination.Length < mem.Length then
                ValueTask.FromException(ArgumentException("Insufficient destination size", nameof destination))
            else
                do mem.CopyTo(destination)
                ValueTask.CompletedTask
