namespace FryProxy.Lib

open System
open System.Buffers

/// <summary>An empty memory owner used before a pooled buffer is rented.</summary>
/// <typeparam name="'a">The type of items stored in the memory.</typeparam>
[<Struct>]
type 'a EmptyLease =
    static let ref: 'a IMemoryOwner = new EmptyLease<'a>()

    /// Gets the shared empty lease reference.
    static member Ref = ref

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
/// <remarks>Do not copy this mutable value type; copies share the pooled lease but maintain independent list state.</remarks>
[<Struct>]
type 'a PooledList =
    val private pool: 'a MemoryPool
    val private cleanup: 'a -> unit
    val mutable private lease: 'a IMemoryOwner

    val private increment: int
    val mutable private size: int

    new(pool: 'a MemoryPool, increment: int, cleanup: 'a -> unit) =
        if increment <= 0 then
            invalidArg (nameof increment) "Must be positive"

        { size = 0
          pool = pool
          cleanup = cleanup
          increment = increment
          lease = EmptyLease.Ref }

    /// <summary>Creates a list using the shared memory pool unless a pool is supplied.</summary>
    /// <param name="pool">The pool used to rent storage; defaults to the shared pool for the item type.</param>
    /// <param name="increment">The positive number of additional items requested whenever storage must grow; defaults to 1.</param>
    /// <param name="cleanup">The callback invoked for each appended item when the list is cleared or disposed.</param>
    static member Default(?pool: 'a MemoryPool, ?increment: int, ?cleanup: 'a -> unit) : 'a PooledList =
        new PooledList<'a>(defaultArg pool MemoryPool.Shared, defaultArg increment 1, defaultArg cleanup ignore)

    /// <summary>Creates a disposable-item list that uses the shared memory pool unless a pool is supplied.</summary>
    /// <param name="increment">The positive number of additional items requested whenever storage must grow.</param>
    /// <param name="pool">The pool used to rent storage; defaults to the shared pool for the item type.</param>
    /// <exception cref="ArgumentException">The increment is zero or negative.</exception>
    static member Disposable<'T when 'T :> IDisposable>(increment: int, ?pool: 'T MemoryPool) : 'T PooledList =
        PooledList.Default(?pool = pool, ?increment = Some increment, cleanup = _.Dispose())

    /// <summary>Appends an item, renting or growing the pooled storage when needed.</summary>
    /// <param name="item">The item to append.</param>
    member this.Append(item: 'a) =
        if this.size = this.lease.Memory.Length then
            let nextSize =
                if this.size > Int32.MaxValue - this.increment then
                    invalidOp "List size exceeds maximum allowed"
                else
                    this.size + this.increment

            let rented = this.pool.Rent(nextSize)
            use old = this.lease
            this.lease <- rented

            do old.Memory.CopyTo(this.lease.Memory)
            do old.Memory.Span.Clear()

        this.lease.Memory.Span[this.size] <- item
        this.size <- this.size + 1

    /// <summary>Gets the length of the currently held memory buffer.</summary>
    /// <remarks>Capacity is zero before the first append and after clearing; a pool may return more memory than requested.</remarks>
    member this.Capacity = this.lease.Memory.Length

    /// <summary>Gets the number of items appended and not yet cleared.</summary>
    member this.Length = this.size

    /// <summary>Finds the first item accepted by a predicate.</summary>
    /// <param name="predicate">The function that tests each item.</param>
    /// <returns>The first matching item, or <c>ValueNone</c> when no item matches.</returns>
    member inline this.TryFind([<InlineIfLambda>] predicate: 'a -> bool) =
        let mutable index = 0
        let mutable result = ValueNone

        while index < this.size && ValueOption.isNone result do
            let item = this.lease.Memory.Span[index]

            if predicate item then
                result <- ValueSome item

            index <- index + 1

        result

    /// <summary>Gets or sets an appended item by its zero-based index, which must be within the appended item range.</summary>
    /// <exception cref="IndexOutOfRangeException">The index is negative or is greater than or equal to the number of appended items.</exception>
    member this.Item
        with get index =
            if index < 0 || index >= this.size then
                raise (IndexOutOfRangeException $"Attempted accessing item #{index} beyond list size {this.size}")

            this.lease.Memory.Span[index]
        and set index value =
            if index < 0 || index >= this.size then
                raise (IndexOutOfRangeException $"Attempted accessing item #{index} beyond list size {this.size}")

            this.lease.Memory.Span[index] <- value

    /// <summary>Runs clean-up for appended items, clears and releases the current buffer, and resets the list for reuse.</summary>
    /// <remarks>Exceptions thrown by the clean-up callback are ignored; clean-up continues with subsequent items.</remarks>
    member this.Clear() =
        for i = 0 to this.size - 1 do
            try
                this.cleanup this.lease.Memory.Span[i]
            with _ ->
                ()

        this.lease.Memory.Span.Clear()
        this.lease.Dispose()
        this.lease <- EmptyLease<'a>.Ref
        this.size <- 0

    /// <summary>Clears the list and releases its pooled storage.</summary>
    member this.Dispose() = this.Clear()

    interface IDisposable with
        member this.Dispose() = this.Clear()
