module FryProxy.Tests.IO.ConnectionTests

open System
open System.Buffers
open System.IO
open FryProxy.IO
open FsUnit
open NUnit.Framework

[<Test>]
let ``disposing borrowed stream pipe discards buffered output and leaves stream open`` () =
    use stream = new MemoryStream()
    let pipe = StreamPipe.Borrow(stream)
    let payload = [| 0x10uy; 0x20uy |]

    pipe.Writer.Write(payload.AsSpan())

    (pipe :> IDisposable).Dispose()

    (fun () -> pipe.Writer.Write(payload))
    |> should throw typeof<InvalidOperationException>

    stream.ToArray() |> should equal Array.empty<byte>
    pipe.Stream.WriteByte(0x30uy)
    stream.ToArray() |> should equal [| 0x30uy |]

[<Test>]
let ``disposing transferred stream pipe disposes its stream`` () =
    use stream = new MemoryStream()
    let pipe = StreamPipe.Transfer(stream)

    (pipe :> IDisposable).Dispose()

    (fun () -> pipe.Stream.WriteByte(0x10uy))
    |> should throw typeof<ObjectDisposedException>
