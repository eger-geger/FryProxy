module FryProxy.Http.Method

#nowarn FS0009

open System
open System.Buffers
open System.Net.Http
open Microsoft.FSharp.NativeInterop

let inline private isTokenByte (value: byte) =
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

let private tryCopyTokens (seq: byte ReadOnlySequence) (chars: Span<char>) =
    let mutable reader = SequenceReader(seq)
    let mutable i = 0
    let mutable v = 0uy
    let mutable ok = true

    while ok && i < chars.Length && reader.TryRead(&v) do
        if isTokenByte v then
            chars[i] <- char v
            i <- i + 1
        else
            ok <- false

    ok

let tryParseMethod (seq: byte ReadOnlySequence) : HttpMethod voption =
    if seq.Length > 64 || seq.Length = 0 then
        ValueNone
    else
        let length = int seq.Length
        let raw = NativePtr.stackalloc<char> length
        let chars = Span<char>(NativePtr.toVoidPtr raw, length)

        if not <| tryCopyTokens seq chars then
            ValueNone
        else
            ValueSome <| HttpMethod.Parse chars
