module FryProxy.Tests.IO.ParserTests

open System
open System.IO
open System.Threading.Tasks
open FryProxy.IO
open FryProxy.IO.BufferedParser
open FsUnit
open NUnit.Framework

[<Test>]
let ``parser requireValue unwraps value some`` () =
    task {
        use cnx = StreamPipe.Borrow(new MemoryStream())
        let! value = Parser.unit (ValueSome 42) |> Parser.requireValue |> Parser.run cnx.Reader
        value |> should equal 42
    }

[<Test>]
let ``parser requireValue fails on value none`` () : Task =
    Assert.ThrowsAsync<ParseError>(fun () ->
        task {
            use cnx = StreamPipe.Borrow(new MemoryStream())
            let! _ = Parser.unit (ValueNone: int voption) |> Parser.requireValue |> Parser.run cnx.Reader
            return ()
        })

[<Test>]
let ``parser discard skips bytes`` () =
    task {
        let source = [| 1uy; 2uy; 3uy; 4uy; 5uy |]
        let stream = new MemoryStream(source, false)
        let rb = StreamPipe.Borrow(stream) :> IConnection
        let! () = Parser.discard 2UL |> Parser.run rb.Reader
        let! remaining = Parser.pickBuffer (Memory(Array.zeroCreate 3)) |> Parser.run rb.Reader
        remaining.ToArray() |> should equal [| 3uy; 4uy; 5uy |]
    }

[<Test>]
let ``parser discard zero bytes is no-op`` () =
    task {
        let source = [| 1uy; 2uy; 3uy |]
        let stream = new MemoryStream(source, false)
        let rb = StreamPipe.Borrow(stream) :> IConnection
        let! () = Parser.discard 0UL |> Parser.run rb.Reader
        let! remaining = Parser.pickBuffer (Memory(Array.zeroCreate source.Length)) |> Parser.run rb.Reader
        remaining.ToArray() |> should equal source
    }

[<Test>]
let ``parser discard fails on uncommitted offset`` () : Task =
    let source = [| 1uy; 2uy; 3uy; 4uy |]

    Assert.ThrowsAsync<ParseError>(fun () ->
        task {
            use cnx = StreamPipe.Borrow(new MemoryStream(source, false))
            // pickByte consumes 1 byte but doesn't commit, leaving offset > 0
            let! _ = Parser.bind (fun _ -> Parser.discard 2UL) Parser.pickByte |> Parser.run cnx.Reader
            return ()
        })

[<Test>]
let ``parser discard after commit works`` () =
    task {
        let source = [| 1uy; 2uy; 3uy; 4uy; 5uy |]
        let stream = new MemoryStream(source, false)
        let rb = StreamPipe.Borrow(stream) :> IConnection
        // pickByte + commit clears offset, then discard should work
        let! one = Parser.pickByte |> Parser.commit |> Parser.run rb.Reader
        one |> should equal 1uy
        let! () = Parser.discard 2UL |> Parser.run rb.Reader
        let! remaining = Parser.pickBuffer (Memory(Array.zeroCreate 2)) |> Parser.run rb.Reader
        remaining.ToArray() |> should equal [| 4uy; 5uy |]
    }

[<Test>]
let ``parser discard reads from stream`` () =
    task {
        let source = [| 1uy; 2uy; 3uy; 4uy; 5uy |]
        let stream = new MemoryStream(source, false)
        let rb = StreamPipe.Borrow(stream) :> IConnection
        // Discard four bytes before reading the remaining byte.
        let! () = Parser.discard 4UL |> Parser.run rb.Reader
        let! remaining = Parser.pickByte |> Parser.run rb.Reader
        remaining |> should equal 5uy
    }

[<Test>]
let ``stream pipe reuses reader`` () =
    use stream = new MemoryStream()
    let connection = StreamPipe.Borrow(stream) :> IConnection

    Object.ReferenceEquals(connection.Reader, connection.Reader) |> should equal true
