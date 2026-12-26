module FryProxy.Tests.Lib.PooledListTests

open System
open System.IO
open System.Runtime.CompilerServices
open FryProxy.Lib
open FsUnit
open NUnit.Framework

[<Test>]
let ``append uses default pool and indexer rejects items outside the list`` () =
    use mutable list = PooledList.Default(increment = 2)

    list.Capacity |> should equal 0
    list.Length |> should equal 0

    (fun () -> list.Item(0) |> ignore)
    |> should throw typeof<IndexOutOfRangeException>

    list.Append 42

    list.Capacity |> should be (greaterThanOrEqualTo 2)
    list.Length |> should equal 1
    list.Item 0 |> should equal 42

    (fun () -> list.Item(1) |> ignore)
    |> should throw typeof<IndexOutOfRangeException>

    (fun () -> list.Item(-1) |> ignore)
    |> should throw typeof<IndexOutOfRangeException>

[<Test>]
let ``tryFind returns the first item accepted by the predicate`` () =
    use mutable list = PooledList.Default(increment = 2)

    list.Append 1
    list.Append 2
    list.Append 4

    list.TryFind(fun value -> value % 2 = 0) |> should equal (ValueSome 2)

[<Test>]
let ``tryFind returns ValueNone when the list is empty or no item matches`` () =
    use mutable list = PooledList.Default(increment = 2)
    let isEven value = value % 2 = 0

    list.TryFind isEven |> should equal (ValueNone: int voption)

    list.Append 1
    list.Append 3

    list.TryFind isEven |> should equal (ValueNone: int voption)

[<Test>]
let ``append grows when actual capacity is full and preserves items`` () =
    use mutable list = PooledList.Default(increment = 2)

    list.Append(0)
    let initialCapacity = list.Capacity

    for value in 1 .. initialCapacity - 1 do
        list.Append(value)

    list.Length |> should equal initialCapacity
    list.Capacity |> should equal initialCapacity

    list.Append(initialCapacity)

    list.Capacity |> should be (greaterThanOrEqualTo (initialCapacity + 2))
    list.Length |> should equal (initialCapacity + 1)

    [ for index in 0 .. list.Length - 1 -> list.Item(index) ]
    |> should equal [ 0..initialCapacity ]

[<Test>]
let ``clear disposes items and allows reuse`` () =
    use mutable list = PooledList<MemoryStream>.Disposable(2)
    let first = new MemoryStream()
    let second = new MemoryStream()

    list.Append(first)
    list.Append(second)
    list.Clear()

    first.CanRead |> should equal false
    second.CanRead |> should equal false
    list.Capacity |> should equal 0
    list.Length |> should equal 0

    (fun () -> list.Item(0) |> ignore)
    |> should throw typeof<IndexOutOfRangeException>

    let reused = new MemoryStream()
    list.Append(reused)
    list.Item(0) |> should equal reused
    list.Clear()

    reused.CanRead |> should equal false
    list.Length |> should equal 0

[<Test>]
let ``clear continues when cleanup throws`` () =
    let first = new MemoryStream()

    let cleanup (stream: MemoryStream) =
        stream.Dispose()

        if Object.ReferenceEquals(stream, first) then
            raise (InvalidOperationException("Cleanup failed."))

    use mutable list = PooledList.Default(increment = 2, cleanup = cleanup)
    let second = new MemoryStream()

    list.Append(first)
    list.Append(second)
    list.Clear()

    first.CanRead |> should equal false
    second.CanRead |> should equal false
    list.Capacity |> should equal 0
    list.Length |> should equal 0

[<Test>]
let ``dispose clears and allows reuse`` () =
    use mutable list = PooledList<MemoryStream>.Disposable(2)
    let first = new MemoryStream()

    list.Append(first)
    list.Dispose()

    first.CanRead |> should equal false
    list.Capacity |> should equal 0
    list.Length |> should equal 0
    list.Dispose()

    let reused = new MemoryStream()
    list.Append(reused)
    list.Item(0) |> should equal reused
    list.Length |> should equal 1

[<TestCase(0)>]
[<TestCase(-1)>]
let ``default factory rejects non-positive increment`` increment =
    (fun () -> PooledList.Default(increment = increment) |> ignore)
    |> should throw typeof<ArgumentException>

[<TestCase(0)>]
let ``default pool disposable factory rejects non-positive increment`` increment =
    (fun () -> PooledList<MemoryStream>.Disposable(increment) |> ignore)
    |> should throw typeof<ArgumentException>

[<Test>]
let ``smallest positive increment is accepted`` () =
    use mutable list = PooledList.Default(increment = 1)

    list.Append(1)

    list.Capacity |> should be (greaterThanOrEqualTo 1)
    list.Length |> should equal 1
    list.Item(0) |> should equal 1

[<Test>]
let ``default factory creates a list with its default increment`` () =
    use mutable list = PooledList.Default()

    list.Append 42

    list.Capacity |> should be (greaterThanOrEqualTo 1)
    list.Length |> should equal 1
    list.Item(0) |> should equal 42

[<Test>]
let ``omitted cleanup leaves items open after clear and dispose`` () =
    use mutable list = PooledList.Default(increment = 2)
    let cleared = new MemoryStream()

    list.Append(cleared)
    list.Clear()

    cleared.CanRead |> should equal true

    let disposed = new MemoryStream()
    list.Append(disposed)
    list.Dispose()

    disposed.CanRead |> should equal true

[<Test>]
let ``scope disposal cleans up appended items`` () =
    let stream = new MemoryStream()

    let createDisposableList () =
        use mutable list = PooledList<MemoryStream>.Disposable(1)
        list.Append stream
        stream

    createDisposableList () |> ignore
    stream.CanRead |> should equal false

[<Test>]
let ``PooledList has expected in-memory size`` () =
    typeof<PooledList<int>>.IsValueType |> should equal true
    Unsafe.SizeOf<PooledList<int>>() |> should equal 32

[<Test>]
let ``indexer setter updates items and rejects indices outside the list`` () =
    use mutable list = PooledList.Default(increment = 2)

    (fun () -> list[0] <- 1) |> should throw typeof<IndexOutOfRangeException>

    list.Append 10
    list.Append 20

    list[0] <- 100
    list[1] <- 200

    list[0] |> should equal 100
    list[1] |> should equal 200
    list.Length |> should equal 2

    (fun () -> list[2] <- 300) |> should throw typeof<IndexOutOfRangeException>

    (fun () -> list[-1] <- 300) |> should throw typeof<IndexOutOfRangeException>

[<Test>]
let ``indexer setter updates survive list growth`` () =
    use mutable list = PooledList.Default(increment = 2)

    list.Append 0
    let initialCapacity = list.Capacity

    for i in 1 .. initialCapacity - 1 do
        list.Append i

    list[0] <- 42
    list[initialCapacity - 1] <- 99

    list.Append initialCapacity

    list[0] |> should equal 42
    list[initialCapacity - 1] |> should equal 99
    list[initialCapacity] |> should equal initialCapacity
