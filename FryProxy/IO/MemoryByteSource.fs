namespace FryProxy.IO

open System
open System.IO.Pipelines
open System.Threading.Tasks

/// Readonly bytes stored in memory.
[<Struct; CustomEquality; CustomComparison>]
type MemoryByteSource(mem: byte ReadOnlyMemory) =

    member _.Memory = mem

    static member Empty = MemoryByteSource(ReadOnlyMemory.Empty)

    override _.Equals(obj) =
        match obj with
        | :? MemoryByteSource as bs -> mem.Span.SequenceEqual(bs.Memory.Span)
        | _ -> false

    override _.GetHashCode() =
        mem.Slice(0, min 10 mem.Length).ToArray()
        |> Array.fold (fun a b -> HashCode.Combine(a, int b)) mem.Length

    interface IComparable with
        member this.CompareTo(obj) =
            match obj with
            | :? MemoryByteSource as bs -> mem.Span.SequenceCompareTo(bs.Memory.Span)
            | _ -> invalidArg (nameof obj) $"{obj} is not {typeof<MemoryByteSource>}"

    interface IByteSource with
        member _.Size = uint64 mem.Length

        member _.Slice(start, length) =
            MemoryByteSource(mem.Slice(start, int length))

        member _.CopyToPipeAsync(writer: PipeWriter) = writer.WriteAsync(mem)

        member this.CopyToMemoryAsync(destination: byte Memory) : ValueTask =
            if destination.Length < mem.Length then
                ValueTask.FromException(ArgumentException("Insufficient destination size", nameof destination))
            else
                do mem.CopyTo(destination)
                ValueTask.CompletedTask

        member _.DiscardAsync() = ValueTask.CompletedTask
