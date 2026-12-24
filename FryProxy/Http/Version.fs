module FryProxy.Http.Version

open System
open System.Buffers

let Prefix = ReadOnlyMemory([| 'H'B; 'T'B; 'T'B; 'P'B; '/'B |])

let BinarySize = Prefix.Length + 3

let HTTP10 = Version(1, 0)
let HTTP11 = Version(1, 1)
let HTTP2 = Version(2, 0)

/// Encodes the HTTP version into the destination buffer.
let encode (version: Version) (destination: byte Span) =
    do Prefix.Span.CopyTo destination

    let offset = Prefix.Length
    destination[offset] <- '0'B + byte version.Major
    destination[offset + 1] <- '.'B
    destination[offset + 2] <- '0'B + byte version.Minor

    offset + 3

/// Decodes the `DIGIT "." DIGIT` version portion of an HTTP-version, as defined by RFC 9112 Section 2.3.
/// Returns `ValueNone` unless the sequence contains exactly one decimal digit on each side of the period.
let inline tryDecode (seq: byte ReadOnlySequence) : Version ValueOption =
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
        ValueOption.map2 (fun maj min -> struct (maj, min))
        <| Tokens.parseDigit major
        <| Tokens.parseDigit minor
        |> ValueOption.map (function
            | 1uy, 0uy -> HTTP10
            | 1uy, 1uy -> HTTP11
            | 2uy, 0uy -> HTTP2
            | maj, min -> Version(int maj, int min))
    else
        ValueNone

/// Parses an HTTP-version (`HTTP-name "/" DIGIT "." DIGIT`) as defined by RFC 9112 Section 2.3.
/// The `HTTP` name is case-sensitive; returns `ValueNone` for any sequence that does not match this syntax.
let inline tryParse (seq: byte ReadOnlySequence) : Version ValueOption =
    let mutable reader = SequenceReader(seq)

    if seq.Length <> 8L then
        ValueNone
    elif reader.IsNext(Prefix.Span, true) then
        tryDecode (seq.Slice(reader.Consumed))
    else
        ValueNone
