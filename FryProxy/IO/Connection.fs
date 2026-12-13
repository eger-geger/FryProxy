namespace FryProxy.IO

open System
open System.IO
open System.IO.Pipelines



/// A borrowed view of a connection's persistent reader and duplex stream.
type IConnection =
    abstract member Reader: PipeReader
    abstract member Stream: Stream


/// Duplex pipe over a stream.
type StreamPipe(stream: Stream, leaveOpen: bool) =
    let reader = PipeReader.Create(stream, StreamPipeReaderOptions(leaveOpen = true))

    let writer = PipeWriter.Create(stream, StreamPipeWriterOptions(leaveOpen = true))

    static member Borrow(stream: Stream) =
        new StreamPipe(stream, leaveOpen = true)

    static member Transfer(stream: Stream) =
        new StreamPipe(stream, leaveOpen = false)

    interface IDisposable with
        member this.Dispose() =
            if not leaveOpen then
                stream.Dispose()

    interface IConnection with
        member this.Reader = reader
        member this.Stream = stream
