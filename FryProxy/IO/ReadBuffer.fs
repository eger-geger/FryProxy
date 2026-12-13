namespace FryProxy.IO

open System
open System.IO
open System.IO.Pipelines
open Microsoft.FSharp.Core

#nowarn "3391"

exception BufferReadError of err: Exception

/// Allows reading stream in packets and exploring them along the way.
type ReadBuffer(mem: Memory<byte>, src: Stream) =
    let pipeReader =
        lazy PipeReader.Create(src, StreamPipeReaderOptions(leaveOpen = true))

    /// The stream being read
    member val Stream = src

    /// Persistent pipe reader for parser operations on this stream.
    member _.Reader = pipeReader.Value

    /// Create another buffered reader using the same memory buffer.
    member _.Share s = ReadBuffer(mem, s)

    /// Number of pending bytes.
    member this.PendingSize = 0
