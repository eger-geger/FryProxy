module FryProxy.Tests.Lib.PooledListTests

open System
open System.IO
open System.Runtime.CompilerServices
open FryProxy.Lib
open FsUnit
open NUnit.Framework

[<Test>]
let ``append uses default pool and indexer rejects items outside the list`` () =
    use mutable list = PooledList.Default()

    list.Capacity |> should equal 0
    list.Length |> should equal 0
    list.ToArray() |> should equal [||]
    list.ToList() |> should equal ([]: int list)

    (fun () -> list.Item(0) |> ignore)
    |> should throw typeof<IndexOutOfRangeException>

    list.Append 42

    list.Capacity |> should be (greaterThanOrEqualTo 1)
    list.Length |> should equal 1
    list.Item 0 |> should equal 42
    list.ToArray() |> should equal [| 42 |]
    list.ToList() |> should equal [ 42 ]

    (fun () -> list.Item(1) |> ignore)
    |> should throw typeof<IndexOutOfRangeException>

    (fun () -> list.Item(-1) |> ignore)
    |> should throw typeof<IndexOutOfRangeException>

[<Test>]
let ``tryFind returns the first item accepted by the predicate`` () =
    use mutable list = PooledList.Default()

    list.Append 1
    list.Append 2
    list.Append 4

    list.TryFind(fun value -> value % 2 = 0) |> should equal (ValueSome 2)

[<Test>]
let ``tryFind returns ValueNone when the list is empty or no item matches`` () =
    use mutable list = PooledList.Default()
    let isEven value = value % 2 = 0

    list.TryFind isEven |> should equal (ValueNone: int voption)

    list.Append 1
    list.Append 3

    list.TryFind isEven |> should equal (ValueNone: int voption)

[<Test>]
let ``Iter applies action to every appended item in order`` () =
    use mutable list = PooledList.Default()
    let visited = ResizeArray<int>()

    list.Append 1
    list.Append 2
    list.Append 3

    list.Iter visited.Add

    visited |> Seq.toList |> should equal [ 1; 2; 3 ]

[<Test>]
let ``append grows when actual capacity is full and preserves items`` () =
    use mutable list = PooledList.Default()

    list.Append(0)
    let initialCapacity = list.Capacity

    for value in 1 .. initialCapacity - 1 do
        list.Append(value)

    list.Length |> should equal initialCapacity
    list.Capacity |> should equal initialCapacity

    list.Append(initialCapacity)

    list.Capacity |> should be (greaterThanOrEqualTo (initialCapacity + 1))
    list.Length |> should equal (initialCapacity + 1)

    list.ToArray() |> should equal [| 0..initialCapacity |]

[<Test>]
let ``increment controls minimum storage growth`` () =
    use mutable list = PooledList.Default(increment = 2)

    list.Append 1
    let initialCapacity = list.Capacity

    for value in 2..initialCapacity do
        list.Append value

    list.Length |> should equal initialCapacity
    list.Capacity |> should equal initialCapacity

    list.Append(initialCapacity + 1)

    list.Capacity |> should be (greaterThanOrEqualTo (initialCapacity + 2))
    list.Length |> should equal (initialCapacity + 1)

    list.ToList() |> should equal [ 1 .. initialCapacity + 1 ]

[<TestCase(0)>]
[<TestCase(-1)>]
let ``default factory rejects non-positive increments`` increment =
    (fun () -> PooledList<int>.Default(increment = increment) |> ignore)
    |> should throw typeof<ArgumentException>

[<Test>]
let ``clear releases storage and allows reuse`` () =
    use mutable list = PooledList.Default()

    list.Append 10
    list.Append 20
    list.Clear()

    list.Capacity |> should equal 0
    list.Length |> should equal 0

    (fun () -> list.Item(0) |> ignore)
    |> should throw typeof<IndexOutOfRangeException>

    list.Append 30
    list.Item(0) |> should equal 30
    list.Clear()
    list.Length |> should equal 0

[<Test>]
let ``dispose clears and allows reuse`` () =
    use mutable list = PooledList.Default()

    list.Append 10
    list.Dispose()

    list.Capacity |> should equal 0
    list.Length |> should equal 0
    list.Dispose()

    list.Append 20
    list.Item(0) |> should equal 20
    list.Length |> should equal 1

[<Test>]
let ``scope disposal does not dispose appended items`` () =
    let stream = new MemoryStream()

    let createDisposableList () =
        use mutable list = PooledList.Default()
        list.Append stream
        stream

    createDisposableList () |> ignore
    stream.CanRead |> should equal true

[<Test>]
let ``PooledList has expected in-memory size`` () =
    Unsafe.SizeOf<PooledList<int>>() |> should equal 24

[<Test>]
let ``indexer setter updates items and rejects indices outside the list`` () =
    use mutable list = PooledList.Default()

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
    use mutable list = PooledList.Default()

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
