module FryProxy.IO.BufferedParser.Parser

open System
open System.Buffers
open System.Collections.Generic
open System.IO.Pipelines
open System.Threading.Tasks
open FryProxy
open FryProxy.Extension
open FryProxy.IO


/// Parser evaluating to a constant value.
let inline unit a : _ Parser =
    fun struct (_, s) -> ParseResult.unit (s, a)

/// Failed parser.
let inline failed reason : Parser<'a> = fun _ -> ParseResult.error reason

/// Execute parsers sequentially.
let inline bind
    ([<InlineIfLambda>] binder: 'a -> 'b Parser)
    ([<InlineIfLambda>] parser: 'a Parser)
    struct (reader, state)
    =
    parser (reader, state)
    |> ParseResult.bind (fun struct (s', a) -> binder a (reader, s'))

/// Transform value inside parser.
let inline map ([<InlineIfLambda>] fn) ([<InlineIfLambda>] parser: 'a Parser) : 'b Parser =
    parser >> ParseResult.map (fun struct (s', a) -> (s', fn a))

/// Ignore parsed value.
let inline ignore p = map ignore p

/// Unwrap parsed value option, failing parser when empty.
let inline requireValue ([<InlineIfLambda>] parser: 'a voption Parser) : 'a Parser =
    parser
    >> ParseResult.bind (function
        | s, ValueSome a -> ParseResult.unit (s, a)
        | _, ValueNone -> ParseResult.error $"failed {typeof<'a voption>} -> {typeof<'a>}")

/// Fail the parser unless parsed value satisfies given condition.
let inline must msg cond parser : Parser<_> =
    let validate struct (s, a) =
        if cond a then
            ParseResult.unit (s, a)
        else
            ParseResult.error $"{a} is not {msg}"

    parser >> ParseResult.bind validate

let inline reset ([<InlineIfLambda>] parser: 'a Parser) struct (reader, state) : 'a ParseResult =
    parser (reader, state)
    |> ParseResult.bind (function
        | Running _, a -> ParseResult.unit (Running 0u, a)
        | Yielded _, _ as result -> ParseResult.unit result)


/// Discard bytes consumed by parser when it succeeds.
let inline commit (parser: _ Parser) struct (reader, state) : _ ParseResult =
    parser (struct (reader, state))
    |> ParseResult.bind (function
        | Running 0u, _ as result -> ParseResult.unit result
        | Yielded _, _ as result -> ParseResult.unit result
        | Running offset, a ->
            reader.DiscardAsync(uint64 offset)
            |> ReadError.task
            |> ValueTask.ofTask
            |> ValueTask.bind (fun discarded ->
                if discarded = (uint64 offset) then
                    ParseResult.unit (Running 0u, a)
                else
                    ParseResult.error "Failed to discard commited bytes"))

/// Commit and execute parser, returning parsed value.
let inline run reader (parser: _ Parser) =
    struct (reader, Running 0u) |> commit parser |> ParseResult.map sndv

/// Parse stream using temporary memory buffer.
let inline runS (parser: 'a Parser) stream =
    task {
        let reader = PipeReader.Create(stream, StreamPipeReaderOptions(leaveOpen = true))
        return! parser |> run reader
    }

/// Commit sub-parser repeatedly as long as it succeeds and return results as list.
let inline eager (parser: 'a Parser) struct (reader, state) =
    ParseResult.liftTask
    <| task {
        let mutable more = true
        let mutable state' = state
        let mutable xs = List.empty

        while more do
            try
                let! s', x = parser (reader, state')
                state' <- s'
                xs <- x :: xs
            with :? ParseError ->
                more <- false

        return struct (state', List.rev xs)
    }

/// Force lazy parser evaluation, failing if not yet completed.
let inline unyielding (parser: 'a StrictParser) struct (reader, state) =
    match state with
    | Running offset -> parser (reader, offset)
    | Yielded pending when pending.Consumed.IsCompleted -> parser (reader, 0u)
    | Yielded pending -> ParseResult.error $"{pending} has not been consumed yet"

/// Lazy parser evaluating to a raw buffer content.
let inline bytes n : IByteBuffer Parser =
    unyielding
    <| fun struct (reader, _) ->
        let span = BufferSpan(reader, uint64 n)
        ParseResult.unit (Yielded span, span)

/// Lazy parser evaluating to another parser to produce a sequence.
let inline unfold generator : struct ('s * 'r) IAsyncEnumerable Parser =
    unyielding
    <| fun struct (reader, state) ->
        let iter = LazyIter(generator, reader, Running state)
        ParseResult.unit (struct (Yielded iter, iter.ToEnumerable()))

/// <summary>
/// Create a parser that decodes exactly <paramref name="n"/> bytes from the reader buffer.
/// </summary>
/// <param name="n">Number of bytes to decode and consume.</param>
/// <param name="fn">
/// Decoding function applied to a sequence backed by the reader's buffer. The sequence is valid only
/// for the duration of the callback; its result must not retain the sequence or any memory derived from it.
/// Copy data that needs to outlive the callback.
/// </param>
let decodeExactly (n: uint32) fn : 'a Parser =
    unyielding
    <| fun struct (reader, offset) ->
        let offset' = offset + n

        if n = 0u then
            ParseResult.unit (Running offset, fn ReadOnlySequence.Empty)
        elif offset' < min offset n then
            ParseResult.error $"Decoding {n} bytes of {typeof<'a>} overflows current offset {offset}"
        elif offset' > uint32 Int32.MaxValue then
            ParseResult.error $"Decoding {n} bytes of {typeof<'a>} exceeds maximum offset size"
        else
            reader.ReadAtLeastAsync(int offset')
            |> ReadError.valueTask
            |> ValueTask.bind (fun result ->
                let buffer = result.Buffer

                if buffer.Length < int64 offset' then
                    try
                        if result.IsCanceled then
                            ValueTask.FromException<_>(OperationCanceledException($"Decoding {typeof<'a>} canceled"))
                        else
                            ParseResult.error $"Decoding {typeof<'a>} has reached the end of stream"
                    finally
                        reader.AdvanceTo(buffer.Start, buffer.End)
                else
                    let offsetPos = buffer.GetPosition(int64 offset)

                    try
                        let value = buffer.Slice(offsetPos, int n) |> fn
                        ParseResult.unit (struct (Running offset', value))
                    finally
                        do reader.AdvanceTo(buffer.Start, buffer.Start))

/// Decode exactly <paramref name="n"/> bytes without consuming them.
let peekExactly (n: uint32) fn : 'a Parser =
    fun struct (reader, offset) ->
        decodeExactly n fn (reader, offset)
        |> ParseResult.map (fun struct (_, value) -> offset, value)

/// Decodes the input through and including the first occurrence of <paramref name="delimiter"/>.
/// The callback receives a sequence backed by the reader's buffer, which is valid only for the duration
/// of the callback. Its result must not retain the sequence or any memory derived from it; copy data
/// that needs to outlive the callback.
let decodeThrough (delimiter: byte) (fn: byte ReadOnlySequence -> 'a) : 'a Parser =
    let errMsg (buffer: byte ReadOnlySequence) reason =
        $"Decoding {typeof<'a>} has {reason} after reading {buffer.Length} bytes"

    unyielding (fun struct (reader, offset) ->
        ParseResult.liftTask
        <| task {
            let offset64 = int64 offset
            let maxOffset64 = int64 UInt32.MaxValue

            let mutable decoded = ValueNone
            let mutable offset' = offset

            while decoded.IsValueNone do
                let! result = reader.ReadAsync() |> ReadError.valueTask

                let buffer = result.Buffer

                let pos = buffer.Slice(int64 offset).PositionOf(delimiter)

                if pos.HasValue then
                    let endPos = buffer.GetPosition(1L, pos.Value)
                    let dst = buffer.Slice(offset64, endPos)

                    if offset64 + dst.Length > maxOffset64 then
                        do reader.AdvanceTo(buffer.Start)
                        raise <| ParseError(errMsg buffer $"overflown the current offset {offset}")
                    else
                        offset' <- offset64 + dst.Length |> uint32

                    try
                        decoded <- ValueSome <| fn dst
                    finally
                        do reader.AdvanceTo(buffer.Start)
                else
                    if buffer.Length > maxOffset64 then
                        do reader.AdvanceTo(buffer.Start)
                        raise <| ParseError(errMsg buffer "exceeded maximum offset size")
                    else
                        offset' <- offset64 + buffer.Length |> uint32
                        do reader.AdvanceTo(buffer.Start, buffer.End)

                    if result.IsCompleted then
                        raise <| ParseError(errMsg buffer "reached the end of stream")

                    if result.IsCanceled then
                        raise <| OperationCanceledException(errMsg buffer "been canceled")

            return! ParseResult.unit (struct (Running offset', decoded.Value))
        })


/// Parser consuming a single 32-bit unsigned integer.
let beUint32: uint32 Parser =
    decodeExactly 4u
    <| fun seq ->
        let mutable reader = SequenceReader<byte>(seq)
        let mutable value = 0

        if reader.TryReadBigEndian(&value) then
            uint32 value
        else
            invalidArg (nameof seq) "Expected 4 bytes"

/// Parser consuming a single 16-bit unsigned integer.
let beUint16: uint16 Parser =
    decodeExactly 2u
    <| fun seq ->
        let mutable reader = SequenceReader<byte>(seq)
        let mutable value = 0s

        if reader.TryReadBigEndian(&value) then
            uint16 value
        else
            invalidArg (nameof seq) "Expected 2 bytes"

/// Parser consuming a single byte.
let pickByte: byte Parser =
    decodeExactly 1u
    <| fun seq ->
        let mutable reader = SequenceReader<byte>(seq)
        let mutable value = 0uy

        if reader.TryRead(&value) then
            value
        else
            invalidArg (nameof seq) "Expected 1 byte"

/// Parses consuming leading sequence of bytes into provided buffer until it fills.
let pickBuffer (dst: byte Memory) : byte ReadOnlyMemory Parser =
    decodeExactly (uint32 dst.Length)
    <| fun seq ->
        do seq.CopyTo(dst.Span)
        Memory.op_Implicit dst

/// Read and discard given number of bytes from the underlying stream.
/// Fails if the parser has uncommitted offset (bytes consumed but not yet committed).
let discard (n: uint64) =
    if n = 0UL then
        unit ()
    else
        unyielding
        <| function
            | reader, 0u ->
                ParseResult.liftTask
                <| task {
                    let! discarded = (reader.DiscardAsync n) |> ReadError.task

                    if discarded < n then
                        return! ParseResult.error $"Discarded {discarded} bytes of {n} before EOF."
                    else
                        return! ParseResult.unit (Running 0u, ())
                }
            | _, some -> ParseResult.error $"Parser parser has {some} uncommitted bytes."
