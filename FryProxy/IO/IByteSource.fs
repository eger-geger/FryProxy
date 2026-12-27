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
