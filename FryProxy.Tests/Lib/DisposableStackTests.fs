module FryProxy.Tests.Lib.DisposableStackTests

open System
open System.IO
open FryProxy.Lib
open FsUnit
open NUnit.Framework

let private disposable (action: unit -> unit) =
    { new IDisposable with
        member _.Dispose() = action () }

[<Test>]
let ``disposes registered functions and objects in reverse order`` () =
    let disposed = ResizeArray<int>()
    let scope = DisposableStack.Empty()

    scope.Add(fun () -> disposed.Add 1)
    scope.Add(disposable (fun () -> disposed.Add 2)) |> ignore
    scope.Add(fun () -> disposed.Add 3)
    scope.Dispose()

    disposed |> should equal [ 3; 2; 1 ]

[<Test>]
let ``registers sequences of functions and disposable objects`` () =
    let disposed = ResizeArray<int>()
    let scope = DisposableStack.Empty()

    let objects: seq<IDisposable> =
        [ disposable (fun () -> disposed.Add 1); disposable (fun () -> disposed.Add 2) ]

    let functions: seq<unit -> unit> =
        [ (fun () -> disposed.Add 3); (fun () -> disposed.Add 4) ]

    scope.AddAll objects
    scope.AddAll functions
    scope.Dispose()

    disposed |> should equal [ 4; 3; 2; 1 ]

[<Test>]
let ``Add returns the registered disposable`` () =
    let scope = DisposableStack.Empty()
    let stream = new MemoryStream()

    let registered = scope.Add(stream)

    obj.ReferenceEquals(registered, stream) |> should equal true
    scope.Dispose()
    stream.CanRead |> should equal false

[<Test>]
let ``constructor registers disposable sequences`` () =
    let disposed = ResizeArray<int>()

    let disposables: seq<IDisposable> =
        [ disposable (fun () -> disposed.Add 1); disposable (fun () -> disposed.Add 2) ]

    let stack = new DisposableStack(disposables)

    stack.Add(fun () -> disposed.Add 3)
    stack.Dispose()

    disposed |> should equal [ 3; 2; 1 ]

[<Test>]
let ``constructor registers callback sequences`` () =
    let disposed = ResizeArray<int>()

    let callbacks: seq<unit -> unit> =
        [ (fun () -> disposed.Add 1); (fun () -> disposed.Add 2) ]

    let stack = new DisposableStack(callbacks)

    stack.Add(fun () -> disposed.Add 3)
    stack.Dispose()

    disposed |> should equal [ 3; 2; 1 ]

[<Test>]
let ``disposes at most once when copied`` () =
    let mutable disposed = 0
    let stack = DisposableStack.Empty()
    stack.Add(fun () -> disposed <- disposed + 1)
    let copy = stack

    stack.Dispose()
    (copy :> IDisposable).Dispose()

    disposed |> should equal 1

[<Test>]
let ``Empty returns a usable empty stack`` () =
    let disposed = ResizeArray<int>()
    let stack = DisposableStack.Empty()

    stack.Add(fun () -> disposed.Add 1)
    stack.Dispose()

    disposed |> should equal [ 1 ]

[<Test>]
let ``raises an aggregate exception for multiple cleanup failures by default`` () =
    let stack = DisposableStack.Empty()
    stack.Add(fun () -> invalidOp "first")
    stack.Add(fun () -> invalidOp "second")

    let error = Assert.Throws<AggregateException>(fun () -> stack.Dispose())

    error.InnerExceptions.Count |> should equal 2

[<Test>]
let ``can suppress cleanup failures and continue disposing`` () =
    let disposed = ResizeArray<int>()
    let stack = DisposableStack.Empty(raiseOnDispose = false)
    stack.Add(fun () -> disposed.Add 1; invalidOp "first")
    stack.Add(fun () -> disposed.Add 2)
    stack.Add(fun () -> disposed.Add 3; invalidOp "third")

    stack.Dispose()

    disposed |> should equal [ 3; 2; 1 ]
