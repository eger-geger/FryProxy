module FryProxy.Http.Tokens

open System
open System.Buffers

[<Literal>]
let WS = ' '

[<Literal>]
let HTAB = '\t'

[<Literal>]
let CRLF = "\r\n"

/// Returns whether every byte in the sequence satisfies the predicate.
let inline matchAll (predicate: byte -> bool) (seq: byte ReadOnlySequence) =
    let mutable reader = SequenceReader(seq)
    let mutable value = 0uy
    let mutable ok = true

    while ok && reader.TryRead(&value) do
        ok <- predicate value

    ok

/// Copies each byte to its corresponding character in a destination span of equal length.
let collectCharsTo (chars: char Span) (seq: byte ReadOnlySequence) =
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
    let value = int value

    (value >= int '0' && value <= int '9')
    || (value >= int 'A' && value <= int 'Z')
    || (value >= int 'a' && value <= int 'z')
    || value = int '!'
    || value = int '#'
    || value = int '$'
    || value = int '%'
    || value = int '&'
    || value = int '\''
    || value = int '*'
    || value = int '+'
    || value = int '-'
    || value = int '.'
    || value = int '^'
    || value = int '_'
    || value = int '`'
    || value = int '|'
    || value = int '~'


/// Returns whether every byte in the sequence is an HTTP token character (`tchar`) as defined by RFC 9110 Section 5.6.2.
/// An empty sequence returns true.
let inline isTokenSequence (seq: byte ReadOnlySequence) = matchAll isTokenChar seq
