namespace FryProxy.IO

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.IO.Pipelines
open System.Net
open System.Net.Sockets

open System.Threading
open System.Threading.Tasks
open Microsoft.FSharp.Core

open FryProxy.Lib
open FryProxy.Extension

/// Potentially reusable buffered connection, disposing which does not necessarily mean closing.
type IPooledConnection =
    inherit IConnection
    inherit IDisposable

    /// Identity of the underlying physical connection.
    abstract member Id: Guid

    /// Close the connection freeing the underlying resources.
    abstract member Close: unit -> unit

module Connection =

    /// Backed by a null stream.
    let Empty =
        { new IPooledConnection with
            member _.Id = Guid.Empty
            member _.Stream = Stream.Null
            member _.Reader = PipeReader.Create(Stream.Null, StreamPipeReaderOptions(leaveOpen = true))
            member _.Writer = PipeWriter.Create(Stream.Null, StreamPipeWriterOptions(leaveOpen = true))
            member _.Close() = ()
            member _.Dispose() = () }



/// Gives temporary exclusive ownership over the pooled connection.
type internal ScopedConnection(id: Guid, stream: Stream, reader: PipeReader, writer: PipeWriter, clear: bool -> unit) =
    let mutable closed = false
    let mutable disposed = false

    override _.ToString() = $"scoped({id})"

    interface IPooledConnection with
        member _.Id = id
        member _.Stream = stream
        member _.Reader = reader
        member _.Writer = writer

        member _.Close() =
            if Interlocked.Exchange(&closed, true) |> not then
                clear true

        member _.Dispose() =
            let alreadyDisposed = Interlocked.Exchange(&disposed, true)

            if not closed && not alreadyDisposed then
                clear closed

type internal PooledConnection(socket: Socket, stream: Stream) =
    let id = Guid.NewGuid()

    let reader = PipeReader.Create(stream)
    let writer = PipeWriter.Create(stream, StreamPipeWriterOptions(leaveOpen = true))

    let mutable idleSince = Stopwatch.GetTimestamp()
    let mutable closed = false

    let clearLease (conn: PooledConnection) close =
        if Interlocked.Exchange(&idleSince, Stopwatch.GetTimestamp()) = 0 && close then
            do conn.Close()

    /// Determine whether internal read buffer is empty.
    member _.IsBufferEmpty =
        match reader.TryRead() with
        | true, result ->
            do reader.AdvanceTo(result.Buffer.Start)
            false
        | false, _ -> true

    /// Determine whether underlying socket connected and has no pending data to be read.
    member _.IsSocketReady =
        socket.Connected && not (socket.Poll(0, SelectMode.SelectRead))

    /// Determine whether the writer has no output waiting to be flushed.
    member _.IsWriterReady = writer.CanGetUnflushedBytes && writer.UnflushedBytes = 0

    /// Determines whether connection is ready to be used.
    member this.IsReady =
        try
            this.IsSocketReady && this.IsBufferEmpty && this.IsWriterReady
        with _ ->
            false

    /// For how long connection remained idle.
    member _.IdleDuration =
        if idleSince <> 0 then
            Stopwatch.GetElapsedTime(idleSince)
        else
            TimeSpan.Zero

    /// Gain temporary exclusive ownership over the connection.
    member this.Lease(notify: bool -> unit) =
        let cleanup close =
            try
                do clearLease this close
            with _ ->
                ()

            try
                do notify close
            with _ ->
                ()

        if Interlocked.Exchange(&idleSince, 0) = 0 then
            invalidOp $"{this} lease already taken"
        else
            new ScopedConnection(id, stream, reader, writer, cleanup)

    /// Close underlying socket and release other connection resources.
    member _.Close() =
        if not <| Interlocked.Exchange(&closed, true) then
            use stack = DisposableStack.Empty(raiseOnDispose = false)

            do ignore <| stack.Add stream
            do ignore <| stack.Add socket
            do stack.Add(fun () -> writer.Complete(ObjectDisposedException(nameof PooledConnection)))

    override _.ToString() =
        let status =
            if idleSince = 0 then
                "active"
            else
                $"passive[{Stopwatch.GetElapsedTime(idleSince)}]"

        $"{status}({id})"

type internal PoolState(endpoint: EndPoint, handler: TimerCallback) as this =
    let id = Guid.NewGuid()
    let queue = Queue<PooledConnection>()
    let timer = new Timer(handler, this, Timeout.Infinite, Timeout.Infinite)

    member _.Id = id
    member _.Endpoint = endpoint
    member _.Queue = queue
    member _.Timer = timer

    /// Updates the timer for the next expiration check.
    member _.Reschedule(timeout: TimeSpan) =
        let maxIdleTime =
            queue |> Seq.fold (fun acc conn -> max acc conn.IdleDuration) TimeSpan.Zero

        let delay = max (timeout - maxIdleTime) TimeSpan.Zero

        do ignore <| timer.Change(delay, Timeout.InfiniteTimeSpan)

// Initialises a fresh pooled connection.
type ConnectionInit = NetworkStream -> Stream ValueTask

/// Pool of outgoing TCP connections paired with a persistent reader. Releases passive connection after a timeout.
type ConnectionPool(bufferSize: int, timeout: TimeSpan) =
    static let defaultInit: ConnectionInit = id >> ValueTask.FromResult<Stream>
    let gate = obj ()
    let disabled = timeout = TimeSpan.Zero
    let stopping = new CancellationTokenSource()
    let connections = Dictionary<EndPoint, PoolState>()

    let connect (init: ConnectionInit) (ip: EndPoint) =
        task {
            let stack = DisposableStack.Empty(raiseOnDispose = false)

            try
                let connectedSocket = stack.Add(new Socket(SocketType.Stream, ProtocolType.Tcp))

                connectedSocket.ReceiveBufferSize <- bufferSize
                do! connectedSocket.ConnectAsync(ip, stopping.Token)

                let networkStream = stack.Add(new NetworkStream(connectedSocket, true))
                let! initialized = init networkStream

                return PooledConnection(connectedSocket, initialized)
            with ex ->
                stack.Dispose()
                return ex.Rethrow()
        }

    /// Closes expired connections within the scheduled pool.
    /// Reschedules the next expiration check or removes the pool when it's empty.
    let expire (state: obj) =
        use stack = DisposableStack.Empty(raiseOnDispose = false)
        let scheduled = state :?> PoolState

        let drainExpired enqueue =
            for _ in 1 .. scheduled.Queue.Count do
                let conn = scheduled.Queue.Dequeue()

                if conn.IdleDuration >= timeout then
                    do stack.Add conn.Close
                else
                    do enqueue conn

        lock gate (fun () ->
            let mutable pool = Unchecked.defaultof<_>

            if not <| connections.TryGetValue(scheduled.Endpoint, &pool) then
                do drainExpired (fun conn -> stack.Add conn.Close)
                do ignore <| stack.Add scheduled.Timer
            elif pool.Id <> scheduled.Id then
                do drainExpired pool.Queue.Enqueue
                do ignore <| stack.Add scheduled.Timer
                do pool.Reschedule(timeout)
            else
                do drainExpired pool.Queue.Enqueue

                if pool.Queue.Count = 0 then
                    do ignore <| connections.Remove(pool.Endpoint)
                    do ignore <| stack.Add pool.Timer
                else
                    do pool.Reschedule(timeout))

    /// Enqueues ready connection back into the pool.
    let enqueue key (conn: PooledConnection) closed =
        if closed then
            do ()
        else if disabled || not conn.IsReady then
            do conn.Close()
        else
            let close =
                lock gate (fun () ->
                    if stopping.IsCancellationRequested then
                        conn.Close
                    else
                        let mutable pool = Unchecked.defaultof<_>

                        if not (connections.TryGetValue(key, &pool)) then
                            pool <- PoolState(key, expire)
                            connections.Add(key, pool)

                        do pool.Queue.Enqueue conn
                        do pool.Reschedule(timeout)
                        ignore)

            do close ()

    /// Attempts to lease ready connection from the pool.
    let rec dequeue key =
        let cnx =
            lock gate (fun () ->
                let mutable pool = Unchecked.defaultof<_>
                let mutable conn = Unchecked.defaultof<_>

                if stopping.IsCancellationRequested || disabled then
                    ValueNone
                elif connections.TryGetValue(key, &pool) && pool.Queue.TryDequeue(&conn) then
                    do pool.Reschedule(timeout)
                    ValueSome conn
                else
                    ValueNone)

        match cnx with
        | ValueNone -> ValueNone
        | ValueSome conn when not conn.IsReady ->
            do conn.Close()
            dequeue key
        | ValueSome conn -> ValueSome(conn.Lease(enqueue key conn))

    let establish init ep =
        task {
            let! conn = connect init ep
            return conn.Lease(enqueue ep conn) :> IPooledConnection
        }

    let clearConnections (stack: DisposableStack) =
        let mutable cnx = Unchecked.defaultof<_>

        for pool in connections.Values do
            while pool.Queue.TryDequeue(&cnx) do
                do stack.Add cnx.Close

            do ignore <| stack.Add pool.Timer

        connections.Clear()

    new(bufferSize) = new ConnectionPool(bufferSize, TimeSpan.FromSeconds(30L))

    /// Acquire a temporary ownership over new or pooled connection, which is returned back to the pool when lease
    /// ends unless it was closed.
    member pool.ConnectAsync(ep: EndPoint) : IPooledConnection ValueTask = pool.ConnectAsync(ep, defaultInit)

    member _.ConnectAsync(ep: EndPoint, init: ConnectionInit) : IPooledConnection ValueTask =
        let isStopped = lock gate (fun () -> stopping.IsCancellationRequested)

        if isStopped then
            ValueTask.FromCanceled<_>(stopping.Token)
        else
            match dequeue ep with
            | ValueSome cnx -> ValueTask.FromResult(cnx)
            | ValueNone -> ValueTask.ofTask(establish init ep)

    /// Release all passive connections and stop producing new one.
    member _.Stop() =
        // execute disposal outside of gate on exit without raising
        use cleanup = DisposableStack.Empty(raiseOnDispose = false)

        lock gate (fun () ->
            do clearConnections cleanup
            do stopping.Cancel())


    interface IDisposable with
        /// Release all passive connections and stop producing new one.
        override pool.Dispose() = pool.Stop()
