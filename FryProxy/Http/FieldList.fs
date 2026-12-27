namespace FryProxy.Http

open System
open System.Buffers
open System.Net
open FryProxy.Lib

#nowarn FS3391

[<Struct>]
type private FieldLease =
    { Used: int
      Owner: byte IMemoryOwner }

    member this.Available = this.Owner.Memory.Length - this.Used

/// <summary>Parses and stores HTTP header fields using pooled buffers for field entries and backing bytes.</summary>
/// <param name="pool">Factory supplying memory pools for backing bytes, parsed fields, and lease tracking.</param>
/// <remarks>
/// Field entries grow in increments of 25 and lease tracking grows in increments of 2.
/// Returned <see cref="T:FryProxy.Http.TypedField"/> values reference memory owned by this list and remain valid until the list is disposed.
/// </remarks>
type FieldList(pool: PoolFactory) =

    let bytes = pool.Create()
    let mutable fields = new PooledList<TypedField>(pool.Create(), 25)
    let mutable rented = new PooledList<FieldLease>(pool.Create(), 2)

    [<TailCall>]
    let rec findAvailableLeaseIndex size i =
        if i = rented.Length then ValueNone
        elif size <= rented[i].Available then ValueSome i
        else findAvailableLeaseIndex size (i + 1)

    /// <summary>Creates a field list backed by the default shared memory pools.</summary>
    new() = new FieldList(PoolFactory.Default())

    static member OfSeq(fields: TypedField seq) =
        let list = new FieldList()

        for field in fields do
            list.Add field

        list

    /// <summary>Adds a typed field to this list without taking ownership of its backing memory.</summary>
    /// <param name="field">The typed field to append.</param>
    member _.Add(field: TypedField) = fields.Append field

    /// Looks up the first field of the specified type in this collection.
    /// <param name="fieldType">The type of field to find.</param>
    /// <returns>The first matching field, or <c>ValueNone</c> when this list does not contain that type.</returns>
    member _.TryFind(fieldType: FieldType) =
        fields.TryFind(fun field ->
            match field.Kind with
            | Typed kind -> kind = fieldType
            | _ -> false)

    /// Looks up the first Content-Length field in this collection.
    member this.ContentLength = this.TryFind FieldType.ContentLength

    /// Looks up the first Connection field in this collection.
    member this.Connection = this.TryFind FieldType.Connection

    /// Looks up the first Host field in this collection.
    member this.Host = this.TryFind FieldType.Host

    /// Looks up the first Expect field in this collection.
    member this.Expect = this.TryFind FieldType.Expect

    /// Looks up the first Transfer-Encoding field in this collection.
    member this.TransferEncoding = this.TryFind FieldType.TransferEncoding

    /// Looks up the first Content-Type field in this collection.
    member this.ContentType = this.TryFind FieldType.ContentType

    /// Looks up the first Max-Forwards field in this collection.
    member this.MaxForwards = this.TryFind FieldType.MaxForwards

    /// <summary>Parses an HTTP field line into pooled storage and appends the resulting field to this list.</summary>
    /// <param name="seq">The raw HTTP field line bytes, optionally terminated by LF or CRLF.</param>
    /// <returns>The parsed <see cref="T:FryProxy.Http.TypedField"/>, or an HTTP status code when the line is invalid or exceeds <see cref="F:System.Int32.MaxValue"/> bytes.</returns>
    member _.TryParse(seq: byte ReadOnlySequence) =
        if seq.Length > int64 Int32.MaxValue then
            Error HttpStatusCode.RequestHeaderFieldsTooLarge
        else
            let len = int seq.Length

            match findAvailableLeaseIndex len 0 with
            | ValueSome i ->
                let lease = rented[i]
                let slice = lease.Owner.Memory.Slice(lease.Used, len)

                match TypedField.tryParseInto slice seq with
                | Ok field ->
                    do fields.Append field
                    do rented[i] <- { lease with Used = lease.Used + field.RentedSize }
                    Ok field
                | err -> err
            | ValueNone ->
                let lease = bytes.Rent(len)

                match TypedField.tryParseInto lease.Memory seq with
                | Ok field ->
                    try
                        do rented.Append { Used = field.RentedSize; Owner = lease }
                    with _ ->
                        lease.Dispose()
                        reraise ()

                    do fields.Append field
                    Ok field
                | err ->
                    do lease.Dispose()
                    err

    /// <summary>Parses a folded continuation and appends it to the last field.</summary>
    /// <param name="seq">The continuation bytes, optionally terminated by LF or CRLF.</param>
    /// <returns>Whether a continuation was appended, or an HTTP status code when the continuation is invalid.</returns>
    member _.TryParseFoldedValue(seq: byte ReadOnlySequence) : Result<bool, HttpStatusCode> =
        let struct (index, field) =
            if fields.Length = 0 then
                invalidOp "Cannot append a folded continuation without a preceding field."
            else
                struct (fields.Length - 1, fields[fields.Length - 1])

        if seq.Length > int64 Int32.MaxValue then
            Error HttpStatusCode.RequestHeaderFieldsTooLarge
        elif field.Value.Length > Int32.MaxValue - int seq.Length then
            Error HttpStatusCode.RequestHeaderFieldsTooLarge
        else
            let lease = bytes.Rent(field.Value.Length + int seq.Length)

            match TypedField.tryParseFoldedValueInto (lease.Memory.Slice(field.Value.Length)) seq with
            | Error status ->
                do lease.Dispose()
                Error status
            | Ok 0 ->
                do lease.Dispose()
                Ok false
            | Ok foldLen ->
                let value = lease.Memory.Slice(0, field.Value.Length + foldLen)

                try
                    rented.Append { Used = value.Length; Owner = lease }
                with _ ->
                    lease.Dispose()
                    reraise ()

                do field.Value.CopyTo(lease.Memory)
                fields[index] <- { field with Value = value }
                Ok true

    /// Returns the parsed fields in their current order.
    member _.ToList() = fields.ToList()

    /// Encodes each HTTP field line into a buffer writer without flushing.
    member inline _.EncodeTo(wr: byte IBufferWriter) =
        for i in 0 .. fields.Length - 1 do
            fields[i].EncodeTo wr

    /// <summary>Clears the fields and releases pooled storage, leaving this list reusable.</summary>
    member _.Clear() =
        fields.Clear()
        rented.Iter(_.Owner.Dispose())
        rented.Clear()

    interface IDisposable with
        member this.Dispose() = this.Clear()
