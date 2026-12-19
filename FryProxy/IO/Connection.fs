namespace FryProxy.IO

open System
open System.IO
open System.IO.Pipelines



/// A borrowed view of a connection's persistent reader, writer and duplex stream.
/// Writes through Writer and Stream must be serialized by the caller. Await and check writer flushes, and flush before
/// writing directly to Stream or returning a pooled connection. Close a pooled connection after a failed, canceled or
/// completed flush. Consumers must not complete Writer and must finish in-flight operations and relinquish acquired
/// buffers before release or close. No write ordering or synchronization is provided.
type IConnection =
    abstract member Reader: PipeReader
    abstract member Writer: PipeWriter
    abstract member Stream: Stream


/// Duplex pipe over a stream.
type StreamPipe(stream: Stream, leaveOpen: bool) =
    let reader = PipeReader.Create(stream, StreamPipeReaderOptions(leaveOpen = true))

    let writer = PipeWriter.Create(stream, StreamPipeWriterOptions(leaveOpen = true))

    new(stream) = new StreamPipe(stream, false)

    static member Borrow(stream: Stream) =
        new StreamPipe(stream, leaveOpen = true)

    static member Transfer(stream: Stream) =
        new StreamPipe(stream, leaveOpen = false)

    member _.Reader = reader
    member _.Writer = writer
    member _.Stream = stream

    interface IDisposable with
        member _.Dispose() =
            try
                // Complete with an error to discard buffered output instead of synchronously flushing during disposal.
                writer.Complete(ObjectDisposedException(nameof StreamPipe))
            finally
                if not leaveOpen then
                    stream.Dispose()

    interface IConnection with
        member this.Reader = this.Reader
        member this.Writer = this.Writer
        member this.Stream = this.Stream
