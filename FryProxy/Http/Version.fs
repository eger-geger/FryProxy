module FryProxy.Http.Version

open System
open System.Buffers
open System.Text

let Prefix = ReadOnlyMemory([| 'H'B; 'T'B; 'T'B; 'P'B; '/'B |])

let create major minor =
    if major > 9uy then
        invalidArg (nameof major) "Major version must be one decimal digit."

    if minor > 9uy then
        invalidArg (nameof minor) "Minor version must be one decimal digit."

    HttpVersion((major <<< 4) ||| minor)

let inline major (HttpVersion value) = value >>> 4
let inline minor (HttpVersion value) = value &&& 0x0Fuy

let BinarySize = Prefix.Length + 3

/// Encodes the HTTP version into the destination buffer.
let encode (version: HttpVersion) (destination: byte Span) =
    do Prefix.Span.CopyTo destination

    let offset = Prefix.Length
    destination[offset] <- '0'B + major version
    destination[offset + 1] <- '.'B
    destination[offset + 2] <- '0'B + minor version

    offset + 3

/// Decodes the `DIGIT "." DIGIT` version portion of an HTTP-version, as defined by RFC 9112 Section 2.3.
/// Returns `ValueNone` unless the sequence contains exactly one decimal digit on each side of the period.
let inline tryDecode (seq: byte ReadOnlySequence) : HttpVersion ValueOption =
    let mutable reader = SequenceReader(seq)
    let mutable major = 0uy
    let mutable separ = 0uy
    let mutable minor = 0uy

    if seq.Length <> 3L then
        ValueNone
    elif
        reader.TryRead(&major)
        && reader.TryRead(&separ)
        && reader.TryRead(&minor)
        && reader.End
        && separ = byte '.'
    then
        ValueOption.map2 create (Tokens.parseDigit major) (Tokens.parseDigit minor)
    else
        ValueNone

/// Parses the `DIGIT "." DIGIT` version portion of an HTTP-version.
/// Raises `FormatException` unless the string contains exactly one decimal digit on each side of the period.
let parseString (value: string) : HttpVersion =
    match tryDecode (ReadOnlySequence(Encoding.ASCII.GetBytes value)) with
    | ValueSome version -> version
    | ValueNone -> raise (FormatException($"Invalid HTTP version: {value}"))

/// Parses an HTTP-version (`HTTP-name "/" DIGIT "." DIGIT`) as defined by RFC 9112 Section 2.3.
/// The `HTTP` name is case-sensitive; returns `ValueNone` for any sequence that does not match this syntax.
let inline tryParse (seq: byte ReadOnlySequence) : HttpVersion ValueOption =
    let mutable reader = SequenceReader(seq)

    if seq.Length <> 8L then
        ValueNone
    elif reader.IsNext(Prefix.Span, true) then
        tryDecode (seq.Slice(reader.Consumed))
    else
        ValueNone
