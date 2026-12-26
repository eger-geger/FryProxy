namespace FryProxy.Lib

open System
open System.Buffers

/// <summary>An empty memory owner used before a pooled buffer is rented.</summary>
/// <typeparam name="'a">The type of items stored in the memory.</typeparam>
type 'a EmptyLease private () =

    static let instance = new EmptyLease<'a>()

    /// <summary>Gets the empty lease for the requested item type.</summary>
    static member Instance = instance

    interface 'a IMemoryOwner with
        member this.Memory = Memory.Empty
        member this.Dispose() = ()

/// <summary>Creates memory pools for arbitrary item types.</summary>
[<Interface>]
type PoolFactory =
    abstract Create<'a> : unit -> 'a MemoryPool

    static member Default() =
        { new PoolFactory with
            member _.Create<'a>() = MemoryPool<'a>.Shared }



/// <summary>A growable list that stores its items in memory rented from a memory pool.</summary>
/// <param name="memoryPool">The pool used to rent storage. It can be omitted from the convenience constructor to use the shared pool. Rents are lazy and occur on the first append and when the current memory is full.</param>
/// <param name="increment">The positive number of additional items requested whenever storage must grow.</param>
/// <param name="cleanup">The callback invoked for each appended item when the list is cleared or disposed.</param>
/// <exception cref="ArgumentException">The increment is zero or negative.</exception>
type 'a PooledList(pool: 'a MemoryPool, increment: int, cleanup: 'a -> unit) =

    let mutable size = 0
    let mutable lease: 'a IMemoryOwner = EmptyLease.Instance

    let nextSize () =
        if size > Int32.MaxValue - increment then
            invalidOp "List size exceeds maximum allowed"
        else
            size + increment

    let validate () =
        if increment <= 0 then
            invalidArg (nameof increment) "Must be positive"

    let checkedIndex index =
        if index < 0 || index >= size then
            raise (IndexOutOfRangeException $"Attempted accessing item #{index} beyond list size {size}")
        else
            index

    do validate ()

    /// <summary>Creates a list that uses the shared memory pool unless a pool is supplied.</summary>
    /// <param name="increment">The positive number of additional items requested whenever storage must grow.</param>
    /// <param name="cleanup">The callback invoked for each appended item when the list is cleared or disposed.</param>
    /// <param name="pool">The pool used to rent storage; defaults to the shared pool for the item type.</param>
    new(increment: int, ?cleanup: 'a -> unit, ?pool: 'a MemoryPool) =
        new PooledList<'a>(defaultArg pool MemoryPool<'a>.Shared, increment, defaultArg cleanup ignore)

    /// <summary>Creates a disposable-item list that uses the shared memory pool unless a pool is supplied.</summary>
    /// <param name="increment">The positive number of additional items requested whenever storage must grow.</param>
    /// <param name="pool">The pool used to rent storage; defaults to the shared pool for the item type.</param>
    /// <exception cref="ArgumentException">The increment is zero or negative.</exception>
    static member Disposable<'T when 'T :> IDisposable>(increment: int, ?pool: 'T MemoryPool) : 'T PooledList =
        new PooledList<_>(increment, _.Dispose(), ?pool = pool)

    /// <summary>Appends an item, renting or growing the pooled storage when needed.</summary>
    /// <param name="item">The item to append.</param>
    member _.Append(item: 'a) =
        if size = lease.Memory.Length then
            let rented = pool.Rent(nextSize ())
            use old = lease
            lease <- rented

            do old.Memory.CopyTo(lease.Memory)
            do old.Memory.Span.Clear()

        lease.Memory.Span[size] <- item
        size <- size + 1

    /// <summary>Gets the length of the currently held memory buffer.</summary>
    /// <remarks>Capacity is zero before the first append and after clearing; a pool may return more memory than requested.</remarks>
    member _.Capacity = lease.Memory.Length

    /// <summary>Gets the number of items appended and not yet cleared.</summary>
    member _.Length = size

    /// <summary>Finds the first item accepted by a predicate.</summary>
    /// <param name="predicate">The function that tests each item.</param>
    /// <returns>The first matching item, or <c>ValueNone</c> when no item matches.</returns>
    member inline _.TryFind([<InlineIfLambda>] predicate: 'a -> bool) =
        let rec find index =
            if index = size then
                ValueNone
            else
                let item = lease.Memory.Span[index]

                if predicate item then ValueSome item else find (index + 1)

        find 0

    /// <summary>Gets or sets an appended item by its zero-based index, which must be within the appended item range.</summary>
    /// <exception cref="IndexOutOfRangeException">The index is negative or is greater than or equal to the number of appended items.</exception>
    member _.Item
        with get index = lease.Memory.Span[checkedIndex index]
        and set index value = lease.Memory.Span[checkedIndex index] <- value

    /// <summary>Runs clean-up for appended items, clears and releases the current buffer, and resets the list for reuse.</summary>
    /// <remarks>Exceptions thrown by the clean-up callback are ignored; clean-up continues with subsequent items.</remarks>
    member _.Clear() =
        for i = 0 to size - 1 do
            try
                cleanup lease.Memory.Span[i]
            with _ ->
                ()

        lease.Memory.Span.Clear()
        lease.Dispose()
        lease <- EmptyLease<'a>.Instance
        size <- 0

    interface IDisposable with
        member this.Dispose() = this.Clear()
