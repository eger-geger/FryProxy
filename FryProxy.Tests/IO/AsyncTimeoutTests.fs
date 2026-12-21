module FryProxy.Tests.IO.AsyncTimeoutTests

open System
open System.IO
open System.Threading
open System.Threading.Tasks

open FryProxy.IO
open FryProxy.Extension

open FsUnit
open Microsoft.FSharp.Collections
open NUnit.Framework

type SlowStream(buff: byte array, timeout) =
    inherit MemoryStream(buff)

    let delay (ct: CancellationToken) tsk =
        task {
            do! Task.Delay(1_000)
            ct.ThrowIfCancellationRequested()
            return! tsk
        }

    new() = new SlowStream(Array.zeroCreate 10, 250)

    override _.CanTimeout = true
    override _.ReadTimeout = timeout
    override _.WriteTimeout = timeout

    override _.ReadAsync(buffer, ct) =
        base.ReadAsync(buffer, ct).AsTask() |> delay ct |> ValueTask.ofTask

    override _.WriteAsync(buffer, ct) =
        base.WriteAsync(buffer, ct).AsTask().AsUnit() |> delay ct |> ValueTask

    override _.WriteAsync(buffer, offset, count, ct) =
        base.WriteAsync(buffer, offset, count, ct).AsUnit() |> delay ct :> Task


[<Test>]
let testAsyncReadTimeout () : Task =
    let buff = Memory(Array.zeroCreate 10)

    Assert.ThrowsAsync<ReadTimeoutException>(fun () ->
        task {
            use ts = new AsyncTimeoutDecorator(new SlowStream())
            let! _ = ts.ReadAsync(buff)
            return ()
        })

[<Test>]
let testAsyncWriteTimeout () : Task =
    let buff = ReadOnlyMemory(Array.zeroCreate 10)

    Assert.ThrowsAsync<WriteTimeoutException>(fun () ->
        task {
            use ts = new AsyncTimeoutDecorator(new SlowStream())
            do! ts.WriteAsync(buff)
            return ()
        })

[<Test>]
let testCopyFromReadTimeout () : Task =
    Assert.ThrowsAsync<ReadTimeoutException>(fun () ->
        task {
            use src = new AsyncTimeoutDecorator(new SlowStream())
            use dst = new MemoryStream(Array.zeroCreate 20)
            do! src.CopyToAsync(dst)
            return ()
        })

[<Test>]
let testCopyToWriteTimeout () : Task =
    Assert.ThrowsAsync<WriteTimeoutException>(fun () ->
        task {
            use dst = new AsyncTimeoutDecorator(new SlowStream())
            use src = new MemoryStream(Array.zeroCreate 10)
            do! src.CopyToAsync(dst)
            return ()
        })

[<Test>]
let testReadWrite () =
    let squares = [| for i in 1..10 -> byte(i * i) |]
    let buf = Memory(Array.zeroCreate 10)

    task {
        let ssb = Array.zeroCreate 10
        use ss = new SlowStream(ssb, 2_000)
        use ts = new AsyncTimeoutDecorator(ss)

        do! ts.WriteAsync(ReadOnlyMemory(squares))
        ssb |> should equal squares

        ts.Seek(0, SeekOrigin.Begin) |> ignore

        let! n = ts.ReadAsync(buf)
        n |> should equal 10
        buf.ToArray() |> should equal squares
    }
