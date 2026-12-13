namespace FryProxy.Lib

open System
open System.Collections.Concurrent

/// Stores clean-up callbacks and invokes them in reverse registration order when disposed.
/// Construct it with a sequence or use <see cref="Empty"/>; the default value is uninitialized.
[<Struct>]
type DisposableStack =
    val private state: BlockingCollection<unit -> unit>
    val private raiseOnDispose: bool

    /// Creates a stack initialised with the supplied callbacks.
    /// The callbacks are invoked in reverse sequence order when the stack is disposed.
    new(cbs: seq<unit -> unit>, raiseOnDispose: bool) =
        let state = new BlockingCollection<_>(ConcurrentStack<unit -> unit>())

        for callback in cbs do
            state.Add callback

        { state = state; raiseOnDispose = raiseOnDispose }

    new(cbs: seq<unit -> unit>) = new DisposableStack(cbs, true)

    /// Creates a stack initialised with the supplied disposable objects.
    /// Their <see cref="IDisposable.Dispose"/> methods are invoked in reverse sequence order when the stack is disposed.
    new(items: seq<IDisposable>, raiseOnDispose: bool) = new DisposableStack(items |> Seq.map _.Dispose, raiseOnDispose)

    new(items: seq<IDisposable>) = new DisposableStack(items |> Seq.map _.Dispose, true)

    /// Creates an initialised stack with no registered clean-up callbacks.
    static member Empty(?raiseOnDispose: bool) =
        new DisposableStack(Seq.empty<IDisposable>, defaultArg raiseOnDispose true)

    /// Creates a stack initialised with the supplied disposable objects.
    /// Their <see cref="IDisposable.Dispose"/> methods are invoked in reverse sequence order when the stack is disposed.
    static member From<'T when 'T :> IDisposable>(items: 'T seq, ?raiseOnDispose: bool) =
        new DisposableStack(items |> Seq.map _.Dispose, defaultArg raiseOnDispose true)

    /// Registers a clean-up callback to run when the stack is disposed.
    /// Throws <see cref="ObjectDisposedException"/> if disposal has already started.
    member this.Add(dispose: unit -> unit) =
        try
            this.state.Add dispose
        with :? InvalidOperationException when this.state.IsAddingCompleted ->
            raise (ObjectDisposedException("DisposableStack"))

    /// Registers a disposable object and returns the same instance.
    /// Throws <see cref="ObjectDisposedException"/> if disposal has already started.
    member this.Add<'T when 'T :> IDisposable>(disposable: 'T) =
        this.Add(disposable.Dispose)

        disposable

    /// Registers each disposable object in the sequence for clean-up.
    /// Objects are disposed in reverse sequence order when the stack is disposed.
    member this.AddAll<'T when 'T :> IDisposable>(items: 'T seq) = items |> Seq.iter (this.Add >> ignore)

    /// Registers each callback in the sequence for clean-up.
    /// Callbacks are invoked in reverse sequence order when the stack is disposed.
    member this.AddAll(cbs: seq<unit -> unit>) = Seq.iter this.Add cbs

    /// Prevents further registrations and runs all registered callbacks in reverse order.
    /// Clean-up continues if a callback throws. Failures are rethrown or aggregated when <c>raiseOnDispose</c> is true.
    member this.Dispose() =
        let sharedState = this.state

        let registered =
            lock sharedState (fun () ->
                if sharedState.IsAddingCompleted then
                    []
                else
                    sharedState.CompleteAdding()
                    sharedState.GetConsumingEnumerable() |> Seq.toList)

        let failures = ResizeArray<exn>()

        for dispose in registered do
            try
                dispose ()
            with error ->
                failures.Add error

        if this.raiseOnDispose then
            match failures.Count with
            | 0 -> ()
            | 1 -> raise failures[0]
            | _ -> raise (AggregateException(failures))

    interface IDisposable with
        member this.Dispose() = this.Dispose()
