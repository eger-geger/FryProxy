module FryProxy.Http.Protocol

open System
open System.Buffers

let VersionPrefix = ReadOnlyMemory([| 'H'B; 'T'B; 'T'B; 'P'B; '/'B |])

let binaryVersionSize = VersionPrefix.Length + 3

let encodeVersion (version: Version) (destination: byte Span) =
    do VersionPrefix.Span.CopyTo destination
    
    let offset = VersionPrefix.Length
    destination[offset] <- '0'B + byte version.Major
    destination[offset + 1] <- '.'B
    destination[offset + 2] <- '0'B + byte version.Minor

    offset + 3

let Http10 = Version(1, 0)
let Http11 = Version(1, 1)

let Http2 = Version(2, 0)

/// Deconstruct major and minor protocol version.
let (|ProtocolVersion|) (ver: Version) = ProtocolVersion(ver.Major, ver.Minor)

/// Determines whether proxy supports message version.
let isSupported ver = ver = Http10 || ver = Http11

/// Decodes the `DIGIT "." DIGIT` version portion of an HTTP-version, as defined by RFC 9112 Section 2.3.
/// Returns `ValueNone` unless the sequence contains exactly one decimal digit on each side of the period.
let inline tryDecode (seq: byte ReadOnlySequence) : Version ValueOption =
    if seq.Length <> 3L then
        ValueNone
    else
        let mutable reader = SequenceReader(seq)
        let mutable major = 0uy
        let mutable separ = 0uy
        let mutable minor = 0uy

        if
            reader.TryRead(&major)
            && reader.TryRead(&separ)
            && reader.TryRead(&minor)
            && reader.End
            && separ = byte '.'
        then
            match Tokens.parseDigit major, Tokens.parseDigit minor with
            | ValueSome major, ValueSome minor -> ValueSome <| Version(int major, int minor)
            | _ -> ValueNone
        else
            ValueNone

/// Parses an HTTP-version (`HTTP-name "/" DIGIT "." DIGIT`) as defined by RFC 9112 Section 2.3.
/// The `HTTP` name is case-sensitive; returns `ValueNone` for any sequence that does not match this syntax.
let inline tryParse (seq: byte ReadOnlySequence) : Version ValueOption =
    if seq.Length <> 8L then
        ValueNone
    else
        let mutable reader = SequenceReader(seq)

        if reader.IsNext(VersionPrefix.Span, true) then
            tryDecode (seq.Slice(reader.Consumed))
        else
            ValueNone
