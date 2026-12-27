module FryProxy.Http.Tokens

open System
open System.Buffers


[<Literal>]
let WS = ' '

[<Literal>]
let HTAB = '\t'

[<Literal>]
let CRLF = "\r\n"

let FieldColon = ReadOnlyMemory ": "B

let LineBreak = ReadOnlyMemory "\r\n"B

let SpaceBytes = ReadOnlyMemory [| ' 'B; '\t'B |]

let BlankBytes = ReadOnlyMemory [| ' 'B; '\t'B; '\n'B; '\v'B; '\f'B; '\r'B |]

/// Writes an HTTP space byte to the destination and returns the next offset.
let inline encodeSpace (destination: byte Span) offset =
    destination[offset] <- ' 'B
    offset + 1

/// Writes an HTTP CRLF line break to the destination and returns the next offset.
let inline encodeLineBreak (destination: byte Span) offset =
    destination[offset] <- '\r'B
    destination[offset + 1] <- '\n'B
    offset + 2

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

/// Parses an ASCII hexadecimal digit (`HEXDIG`), as defined by RFC 9112 Section 7.1.1, to its numeric value.
/// Returns `ValueNone` if the byte is not an ASCII hexadecimal digit.
let inline tryParseHexDigit (value: byte) : byte voption =
    if value >= '0'B && value <= '9'B then
        ValueSome(value - '0'B)
    elif value >= 'A'B && value <= 'F'B then
        ValueSome(value - 'A'B + 10uy)
    elif value >= 'a'B && value <= 'f'B then
        ValueSome(value - 'a'B + 10uy)
    else
        ValueNone

/// Returns whether every byte in the sequence satisfies the predicate.
let inline matchAll ([<InlineIfLambda>] predicate: byte -> bool) (seq: byte ReadOnlySequence) =
    let mutable reader = SequenceReader(seq)
    let mutable value = 0uy
    let mutable ok = true

    while ok && reader.TryRead(&value) do
        ok <- predicate value

    ok

/// Returns a slice of the sequence with all trailing bytes matching the predicate removed.
let inline trimSuffixWhile ([<InlineIfLambda>] predicate: byte -> bool) (seq: byte ReadOnlySequence) =
    let mutable length = seq.Length
    let mutable trimming = true

    while trimming && length > 0L do
        let lastByte = seq.Slice(length - 1L, 1L).FirstSpan[0]

        if predicate lastByte then
            length <- length - 1L
        else
            trimming <- false

    seq.Slice(0L, length)

/// Returns the sequence with one matching trailing byte removed, or the original sequence when it is empty or ends with another byte.
let inline trimSuffixByte (suffix: byte) (seq: byte ReadOnlySequence) =
    if seq.Length < 1L then
        seq
    elif suffix = seq.Slice(seq.Length - 1L).FirstSpan[0] then
        seq.Slice(0L, seq.Length - 1L)
    else
        seq

/// Removes a terminal line break.
let inline trimLineBreak (seq: byte ReadOnlySequence) =
    let trimmed = (trimSuffixByte '\n'B seq)

    if trimmed.Length < seq.Length then
        trimSuffixByte '\r'B trimmed
    else
        trimmed

let inline trimTrailingSpace (seq: byte ReadOnlySequence) =
    trimSuffixWhile (fun b -> b = ' 'B || b = '\t'B) seq

/// Removes leading and trailing whitespace.
let inline trimSpace (seq: byte ReadOnlySequence) =
    let mutable reader = SequenceReader(seq)
    do ignore <| reader.AdvancePastAny(SpaceBytes.Span)
    trimTrailingSpace reader.UnreadSequence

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
