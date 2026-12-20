module FryProxy.Http.Tokens

open System
open System.Buffers


[<Literal>]
let WS = ' '

[<Literal>]
let HTAB = '\t'

[<Literal>]
let CRLF = "\r\n"

let SpaceBytes = ReadOnlyMemory [| ' 'B; '\t'B |]

let BlankBytes = ReadOnlyMemory [| ' 'B; '\t'B; '\n'B; '\v'B; '\f'B; '\r'B |]

/// Returns whether the sequence is empty or contains only ASCII whitespace bytes (SP, HTAB, LF, VT, FF, or CR).
let inline isBlank (seq: byte ReadOnlySequence) =
    let mutable reader = SequenceReader(seq)
    let mutable prefix = ReadOnlySequence.Empty
    let mutable ok = true

    while ok && reader.TryReadToAny(&prefix, BlankBytes.Span) do
        ok <- prefix.IsEmpty

    ok && reader.End

/// Parses an ASCII decimal digit (`DIGIT`), as defined by RFC 9110 Section 5.6.1, to its numeric value.
/// Returns `ValueNone` if the byte is not an ASCII digit.
let inline parseDigit (value: byte) : byte voption =
    if value >= '0'B && value <= '9'B then
        ValueSome(value - '0'B)
    else
        ValueNone

/// Returns whether every byte in the sequence satisfies the predicate.
let inline matchAll (predicate: byte -> bool) (seq: byte ReadOnlySequence) =
    let mutable reader = SequenceReader(seq)
    let mutable value = 0uy
    let mutable ok = true

    while ok && reader.TryRead(&value) do
        ok <- predicate value

    ok

/// Reads bytes up to the next SP or HTAB and advances past the complete contiguous separator run.
/// Returns false if no separator is present.
let inline tryReadToWhitespace (seq: byte ReadOnlySequence outref, reader: byte SequenceReader byref) =
    let ok = reader.TryReadToAny(&seq, SpaceBytes.Span, advancePastDelimiter = false)

    if ok then
        do ignore <| reader.AdvancePastAny(SpaceBytes.Span)

    ok

/// Reads bytes up to the next LF, consumes it, and excludes an immediately preceding CR from the result.
/// Accepts either LF or CRLF and returns false if neither is present.
let inline tryReadToLineBreak (seq: byte ReadOnlySequence outref, reader: byte SequenceReader byref) =
    let ok = reader.TryReadTo(&seq, '\n'B, advancePastDelimiter = true)

    if ok && not seq.IsEmpty && seq.Slice(seq.Length - 1L).FirstSpan[0] = '\r'B then
        seq <- seq.Slice(0L, seq.Length - 1L)

    ok

/// Copies each byte to its corresponding character in a destination span of equal length.
let copyCharsTo (chars: char Span) (seq: byte ReadOnlySequence) =
    if int64 chars.Length <> seq.Length then
        invalidArg (nameof chars) "Destination span length must match the sequence length."

    let mutable reader = SequenceReader(seq)
    let mutable index = 0
    let mutable value = 0uy

    while reader.TryRead(&value) do
        chars[index] <- char value
        index <- index + 1

/// Returns whether a byte is an HTTP token character (`tchar`) as defined by RFC 9110 Section 5.6.2.
let inline isTokenChar (value: byte) =
    (value >= '0'B && value <= '9'B)
    || (value >= 'A'B && value <= 'Z'B)
    || (value >= 'a'B && value <= 'z'B)
    || value = '!'B
    || value = '#'B
    || value = '$'B
    || value = '%'B
    || value = '&'B
    || value = '\''B
    || value = '*'B
    || value = '+'B
    || value = '-'B
    || value = '.'B
    || value = '^'B
    || value = '_'B
    || value = '`'B
    || value = '|'B
    || value = '~'B

/// Returns whether every byte in the sequence is an HTTP token character (`tchar`) as defined by RFC 9110 Section 5.6.2.
/// An empty sequence returns true.
let inline isTokenSequence (seq: byte ReadOnlySequence) = matchAll isTokenChar seq
