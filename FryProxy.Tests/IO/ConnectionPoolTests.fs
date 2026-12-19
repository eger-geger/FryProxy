module FryProxy.Tests.IO.ConnectionPoolTests

open System
open System.Buffers
open System.IO
open System.Linq
open System.Net.Sockets
open System.Threading.Tasks
open FryProxy.IO
open FryProxy.Lib
open FryProxy.Tests.IO
open FsUnit
open FsUnitTyped
open NUnit.Framework

[<Literal>]
let private BufferSize = 0x800

[<Literal>]
let private WaitMs = 3000

[<Literal>]
let private PollMs = 25

let private payload: byte ReadOnlyMemory =
    ReadOnlyMemory([| 0x10uy; 0x20uy; 0x30uy; 0x40uy |])

let private connectAndPrime (pool: ConnectionPool) (server: Echo.Server) =
    task {
        let! connection = pool.ConnectAsync(server.Endpoint)
        do! connection.Stream.WriteAsync(payload)

        let! size = Echo.readSize connection.Stream
        size |> should equal payload.Length

        return connection
    }

let private runConcurrently count (action: int -> 'a ValueTask) =
    task {
        let gate =
            TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

        let operations =
            Array.init count (fun index ->
                task {
                    do! gate.Task
                    return! action index
                })

        gate.SetResult(())
        return! Task.WhenAll operations
    }

[<Test>]
let ``disposed lease reuses the established connection`` () =
    task {
        use pool = new ConnectionPool(BufferSize, TimeSpan.FromSeconds(5.0))
        use server = new Echo.Server(BufferSize)

        use! first = connectAndPrime pool server
        
        do! Echo.writeSize first.Stream payload.Length
        let echoed = Array.zeroCreate<byte> payload.Length
        do! first.Stream.ReadExactlyAsync(Memory(echoed))
        echoed |> should equal (payload.ToArray())
        
        first.Dispose()

        use! second = pool.ConnectAsync(server.Endpoint)
        second.Id |> should equal first.Id

        let! result = second.Writer.WriteAsync(payload)
        result.IsCanceled |> should equal false
        result.IsCompleted |> should equal false
        
        let! size = Echo.readSize second.Stream
        size |> should equal payload.Length
    }

[<Test>]
let ``lease with unflushed writer output is not reused`` () =
    task {
        use pool = new ConnectionPool(BufferSize, TimeSpan.FromSeconds(5.0))
        use server = new Echo.Server(BufferSize)

        use! first = connectAndPrime pool server
        first.Writer.Write(payload.Span)
        first.Dispose()

        let! second = pool.ConnectAsync(server.Endpoint)
        use second = second

        second.Id |> shouldNotEqual first.Id
    }

[<Test>]
let ``connection with unread data is not reused`` () =
    task {
        use pool = new ConnectionPool(BufferSize, TimeSpan.FromSeconds(5.0))
        use server = new Echo.Server(BufferSize)

        use! first = connectAndPrime pool server
        do! Echo.writeSize first.Stream payload.Length

        let! result = first.Reader.ReadAsync()
        let pendingBytes = result.Buffer.Length
        first.Reader.AdvanceTo(result.Buffer.Start)

        pendingBytes |> should equal payload.Length

        first.Dispose()

        let! second = pool.ConnectAsync(server.Endpoint)
        use second = second

        second.Id |> shouldNotEqual first.Id
    }

[<Test>]
let ``closed lease is not reused`` () =
    task {
        use pool = new ConnectionPool(BufferSize, TimeSpan.FromSeconds(5.0))
        use server = new Echo.Server(BufferSize)

        use! first = connectAndPrime pool server
        do first.Close()

        let! second = pool.ConnectAsync(server.Endpoint)
        use second = second

        second.Id |> shouldNotEqual first.Id
    }

[<Test>]
let ``passive connection expires`` () =
    task {
        use pool = new ConnectionPool(BufferSize, TimeSpan.FromMilliseconds(300.0))
        use server = new Echo.Server(BufferSize)

        let! connection = connectAndPrime pool server
        connection.Dispose()

        server.ConnectionCount() |> should equal 1
        Assert.That<int>(server.ConnectionCount, Is.EqualTo(0).After(WaitMs, PollMs))
    }

[<Test>]
let ``zero timeout disables pooling`` () =
    task {
        use pool = new ConnectionPool(BufferSize, TimeSpan.Zero)
        use server = new Echo.Server(BufferSize)

        use! first = connectAndPrime pool server
        first.Dispose()

        let! second = pool.ConnectAsync(server.Endpoint)
        use second = second

        second.Id |> shouldNotEqual first.Id
    }

[<Test>]
let ``stopping closes pooled connections and rejects new leases`` () =
    task {
        use pool = new ConnectionPool(BufferSize, TimeSpan.FromSeconds(5.0))
        use server = new Echo.Server(BufferSize)

        let! first = connectAndPrime pool server
        let! second = connectAndPrime pool server
        server.ConnectionCount() |> should equal 2

        first.Dispose()
        second.Dispose()

        pool.Stop()

        Assert.That<int>(server.ConnectionCount, Is.EqualTo(0).After(WaitMs, PollMs))
        pool.ConnectAsync(server.Endpoint).IsCanceled |> should be True
    }

[<Test>]
let ``release racing with stop closes the passive connection`` () =
    task {
        use pool = new ConnectionPool(BufferSize, TimeSpan.FromSeconds(5.0))
        use server = new Echo.Server(BufferSize)

        let! connection = connectAndPrime pool server
        let gate = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

        let returnLease: Task =
            task {
                do! gate.Task
                connection.Dispose()
            }

        let stopPool: Task =
            task {
                do! gate.Task
                pool.Stop()
            }

        do gate.SetResult()
        do! Task.WhenAll [| returnLease; stopPool |]

        Assert.That<int>(server.ConnectionCount, Is.EqualTo(0).After(WaitMs, PollMs))
    }

[<Test>]
let ``an initializer may complete after stop`` () =
    task {
        use pool = new ConnectionPool(BufferSize, TimeSpan.FromSeconds(5.0))
        use server = new Echo.Server(BufferSize)

        let initStarted =
            TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

        let finishInit =
            TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

        let init (networkStream: NetworkStream) : Stream ValueTask =
            ValueTask<Stream>(
                task {
                    do initStarted.SetResult()
                    do! finishInit.Task
                    return networkStream :> Stream
                }
            )

        let connecting = pool.ConnectAsync(server.Endpoint, init).AsTask()
        do! initStarted.Task

        do pool.Stop()
        do finishInit.SetResult()

        let! cnx = connecting
        do cnx.Dispose()

        Assert.That<int>(server.ConnectionCount, Is.EqualTo(0).After(WaitMs, PollMs))
    }

[<Test>]
let ``concurrent release do not lease a physical connection twice`` () =
    task {
        let par = 24
        use pool = new ConnectionPool(BufferSize, TimeSpan.FromSeconds(5.0))
        use server = new Echo.Server(BufferSize)

        let! initial = runConcurrently par (fun _ -> pool.ConnectAsync(server.Endpoint))
        use scope = DisposableStack.From(initial)

        let initialIds = initial |> Array.map _.Id

        initialIds |> Array.distinct |> shouldHaveLength par

        let! _ = runConcurrently par (fun i -> ValueTask<unit>(task { initial[i].Dispose() }))

        let! repeated =
            [ for _ in 1..par do
                  pool.ConnectAsync(server.Endpoint).AsTask() ]
            |> Task.WhenEach
            |> _.Select(_.Result)
            |> _.ToArrayAsync()

        scope.AddAll repeated

        repeated |> Array.map _.Id |> should equivalent <| initialIds
    }

[<Test>]
let ``reusing the oldest connection does not expire a younger one early`` () =
    task {
        let timeout = TimeSpan.FromSeconds(3.0)
        use pool = new ConnectionPool(BufferSize, timeout)
        use server = new Echo.Server(BufferSize)

        let! older = connectAndPrime pool server
        let! younger = connectAndPrime pool server
        older.Dispose()

        do! Task.Delay(TimeSpan.FromSeconds(1.5))
        younger.Dispose()

        let! reused = pool.ConnectAsync(server.Endpoint)
        use reused = reused

        reused.Id |> should equal older.Id

        do! Task.Delay(TimeSpan.FromSeconds(2.0))
        server.ConnectionCount() |> should equal 2
        Assert.That<int>(server.ConnectionCount, Is.EqualTo(1).After(2000, PollMs))
    }

[<Test>]
let ``initializer failure closes the newly connected socket`` () =
    task {
        use pool = new ConnectionPool(BufferSize, TimeSpan.FromSeconds(5.0))
        use server = new Echo.Server(BufferSize)
        let mutable accepted = false

        let init (_: NetworkStream) : Stream ValueTask =
            ValueTask<Stream>(
                task {
                    let deadline = DateTime.UtcNow + TimeSpan.FromSeconds(3.0)

                    while server.ConnectionCount() = 0 && DateTime.UtcNow < deadline do
                        do! Task.Delay(10)

                    if server.ConnectionCount() = 0 then
                        return raise (TimeoutException("server did not accept connection"))
                    else
                        accepted <- true
                        return raise (InvalidOperationException("initialization failed"))
                }
            )

        let mutable failureMessage = ""

        try
            let! _ = pool.ConnectAsync(server.Endpoint, init)
            ()
        with :? InvalidOperationException as ex ->
            failureMessage <- ex.Message

        failureMessage |> should equal "initialization failed"
        accepted |> should be True
        Assert.That<int>(server.ConnectionCount, Is.EqualTo(0).After(WaitMs, PollMs))
    }
