namespace FryProxy.IO

open System.IO
open System.IO.Pipelines

/// A borrowed view of a connection's persistent reader and duplex stream.
type IConnection =
    abstract member Reader: PipeReader
    abstract member Stream: Stream
