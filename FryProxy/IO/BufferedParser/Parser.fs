module FryProxy.IO.BufferedParser.Parser

open System
open System.Buffers
open System.Buffers.Binary
open System.Collections.Generic
open FryProxy.Extension
open FryProxy.IO
open ParseResult

/// Parser evaluating to a constant value.
let inline unit a : Parser<'a> = fun struct (_, s) -> unit (s, a)

/// Failed parser.
let inline failed reason : Parser<'a> = fun _ -> error reason

/// Execute parsers sequentially.
let inline bind (binder: 'a -> Parser<'b>) (parser: Parser<'a>) : Parser<'b> =
    fun struct (rb, s) ->
        liftTask
        <| task {
            let! s', a = parser (rb, s)
            return! binder a (rb, s')
        }

/// Transform value inside parser.
let inline map fn (parser: Parser<'a>) : Parser<'b> =
    parser >> map (fun struct (s', a) -> (s', fn a))

/// Ignore parsed value.
let inline ignore p = map ignore p

/// Unwrap parsed value option, failing parser when empty.
let inline flatmap (fn: 'a -> 'b Option) (parser: Parser<'a>) : Parser<'b> =
    parser
    >> ParseResult.bind (fun struct (s, a) ->
        match fn a with
        | Some b -> ParseResult.unit (s, b)
        | None -> error $"failed {typeof<'a>} -> {typeof<'b>}")

/// Fail the parser unless parsed value satisfies given condition.
let inline must msg cond parser : Parser<_> =
    let validate struct (s, a) =
        if cond a then
            ParseResult.unit (s, a)
        else
            error $"{a} is not {msg}"

    parser >> ParseResult.bind validate

/// Discard bytes consumed by parser when it succeeds.
let inline commit (parser: Parser<'a>) : Parser<'a> =
    fun struct (rb, state) ->
        parser (rb, state)
        |> ParseResult.map (fun struct (s', a) ->
            match s' with
            | Running { Offset = 0us } -> s', a
            | Running { Offset = lo } -> let _ = rb.Discard(int lo) in Running { Offset = 0us }, a
            | Yielded _ as ls -> ls, a)

/// Commit and execute parser, returning parsed value.
let inline run rb (parser: _ Parser) =
    struct (rb, Running { Offset = 0us }) |> commit parser |> ParseResult.map sndv

/// Parse stream using temporary memory buffer.
let inline runS (parser: Parser<'a>) stream =
    task {
        use lease = MemoryPool<byte>.Shared.Rent(1024)
        let rb = ReadBuffer(lease.Memory, stream)
        return! parser |> run rb
    }

/// Commit sub-parser repeatedly as long as it succeeds and return results as list.
let inline eager (parser: Parser<'a>) : Parser<'a list> =
    fun struct (rb, s) ->
        liftTask
        <| task {
            let mutable state = s
            let mutable proceed = true
            let mutable xs = List.empty

            while proceed do
                try
                    let! s', x = parser (rb, state)
                    state <- s'
                    xs <- x :: xs
                with :? ParseError ->
                    proceed <- false

            return state, List.rev xs
        }

/// Force lazy parser evaluation, failing if not yet completed.
let inline unyielding (parser: 'a StrictParser) : 'a Parser =
    fun struct (rb, s) ->
        match s with
        | Running state -> parser (rb, state)
        | Yielded x when x.Consumed.IsCompleted -> parser (rb, { Offset = 0us })
        | Yielded x -> error $"{x} has not been consumed yet"

/// Lazy parser evaluating to a raw buffer content.
let inline bytes n : IByteBuffer Parser =
    unyielding
    <| fun struct (rb, _) ->
        let span = BufferSpan(rb, uint64 n)
        ParseResult.unit (Yielded span, span)

/// Lazy parser evaluating to another parser to produce a sequence.
let inline unfold generator : struct ('s * 'r) IAsyncEnumerable Parser =
    unyielding
    <| fun struct (rb, state) ->
        let iter = LazyIter(generator, rb, Running state)
        ParseResult.unit (Yielded iter, iter.ToEnumerable())

/// <summary>
/// Create a parser consuming buffered bytes on each successful read.
/// </summary>
/// <param name="decode">
/// Byte parsing function which is given reader buffer and returns
/// an optional tuple of consumed bytes count and parsed value.
/// </param>
let decoder decode : Parser<'a> =
    let tryDecode offset (mem: ReadOnlyMemory<byte>) =
        mem.Slice(int offset)
        |> decode
        |> ValueOption.map (fun struct (n, v) -> Running { Offset = offset + n }, v)

    let fail cause =
        error $"Decoding {typeof<'a>} failed: {cause}"

    unyielding
    <| fun struct (rb, { Offset = offset }) ->
        if int offset > rb.Capacity then
            fail "offset beyond capacity"
        else
            match tryDecode offset rb.Pending with
            | ValueSome(s, x) -> ParseResult.unit (s, x)
            | ValueNone ->
                liftTask
                <| task {
                    let! pending = rb.Pick()

                    match tryDecode offset pending with
                    | ValueSome(s, x) -> return struct (s, x)
                    | ValueNone -> return! fail "unable to decode byte sequence"
                }



/// Parser consuming a single 32-bit unsigned integer.
let beUint32: uint32 Parser =
    decoder (fun buf ->
        if buf.Length < 4 then
            ValueNone
        else
            ValueSome(4us, BinaryPrimitives.ReadUInt32BigEndian(buf.Span)))

/// Parser consuming a single 16-bit unsigned integer.
let beUint16: uint16 Parser =
    decoder (fun buf ->
        if buf.Length < 2 then
            ValueNone
        else
            ValueSome(2us, BinaryPrimitives.ReadUInt16BigEndian(buf.Span)))

/// Parser consuming a single byte.
let pickByte: byte Parser =
    decoder (fun buf ->
        if buf.IsEmpty then
            ValueNone
        else
            ValueSome struct (1us, buf.Slice(0, 1).Span[0]))

/// Parses consuming leading sequence of bytes into provided buffer until it fills.
let pickBuffer (dst: byte Memory) : byte ReadOnlyMemory Parser =
    unyielding
    <| fun struct (rb, { Offset = offset }) ->
        if offset > 0us then
            error "parser must be commited"
        else
            liftTask
            <| task {
                let! written = ReadBuffer.copyToBuffer rb dst

                if written <> uint64 dst.Length then
                    return! error $"Copied {written} bytes of {dst.Length} before EOF."
                else
                    return Running { Offset = 0us }, ReadOnlyMemory(dst.ToArray())
            }

/// Read and discard given number of bytes from the underlying stream.
/// Fails if the parser has uncommitted offset (bytes consumed but not yet committed).
let discard (n: uint64) =
    if n = 0UL then
        unit ()
    else
        unyielding
        <| fun struct (rb, { Offset = offset }) ->
            if offset > 0us then
                error "parser must be committed"
            else
                liftTask
                <| task {
                    let! discarded = ReadBuffer.discard rb n

                    if discarded <> n then
                        return! error $"Discarded {discarded} bytes of {n} before EOF."
                    else
                        return Running { Offset = 0us }, ()
                }
