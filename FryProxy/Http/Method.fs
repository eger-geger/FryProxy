module FryProxy.Http.Method

#nowarn FS0009

open System
open System.Buffers
open System.Net.Http
open Microsoft.FSharp.NativeInterop

[<Literal>]
let MaxSize = 64

let tryParse (seq: byte ReadOnlySequence) : HttpMethod voption =
    if seq.Length > MaxSize || seq.Length = 0 || not (Tokens.isTokenSequence seq) then
        ValueNone
    else
        let raw = NativePtr.stackalloc<char> (int seq.Length)
        let chars = Span<char>(NativePtr.toVoidPtr raw, int seq.Length)
        do Tokens.collectCharsTo chars seq
        ValueSome <| HttpMethod.Parse chars
