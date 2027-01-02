namespace FryProxy.IO

open System
open System.IO
open System.IO.Pipelines
open System.Threading.Tasks

/// A byte source with a known size, intended to be consumed once. Slices may share its consumption state.
type IByteSource =

    /// Number of bytes in the source.
    abstract Size: uint64

    /// Slice the source to copy only a part of it. The slice may share consumption state with the source.
    abstract Slice: start: int * length: uint64 -> IByteSource

    /// Asynchronously consume the source by copying its bytes to memory.
    abstract CopyToMemoryAsync: byte Memory -> ValueTask

    /// Asynchronously consume the source by copying its bytes to a pipe writer.
    abstract CopyToPipeAsync: PipeWriter -> ValueTask<FlushResult>

    /// Asynchronously discard the source without copying its bytes.
    abstract DiscardAsync: unit -> ValueTask

/// A reusable empty source whose copy operations complete immediately without writing or flushing destinations.
[<Sealed>]
type EmptyByteSource private () =
    static let instance = EmptyByteSource() :> IByteSource

    static member Instance = instance

    interface IByteSource with
        member _.Size = 0UL

        member _.Slice(start, length) =
            if start <> 0 then
                raise (ArgumentOutOfRangeException(nameof start))

            if length <> 0UL then
                raise (ArgumentOutOfRangeException(nameof length))

            instance

        member _.CopyToMemoryAsync(_: byte Memory) = ValueTask.CompletedTask

        member _.CopyToPipeAsync(_: PipeWriter) = ValueTask<FlushResult>(FlushResult())

        member _.DiscardAsync() = ValueTask.CompletedTask

[<AutoOpen>]
module ByteSourceExtensions =

    type IByteSource with

        /// Asynchronously consume the source and return its bytes in a new array.
        member this.ReadAsync() =
            task {
                use acc = new MemoryStream()
                do! this.CopyToStreamAsync(acc)
                return acc.ToArray()
            }

        /// Consume the source by copying all bytes to the stream using a temporary pipe writer.
        member this.CopyToStreamAsync(stream: Stream) =
            task {
                let writer = PipeWriter.Create(stream, StreamPipeWriterOptions(leaveOpen = true))
                let! _ = this.CopyToPipeAsync(writer)
                writer.Complete()
            }
