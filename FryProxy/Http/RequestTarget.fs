[<RequireQualifiedAccess>]
module FryProxy.Http.RequestTarget

open System
open System.Buffers
open System.Net
open System.Net.Http

[<Literal>]
let MaxRequestTargetSize = 8192

let inline private isAllowedChar (value: byte) =
    value > 0x20uy && value < 0x7Fuy && value <> byte '#'

let inline private isRequestTargetSequence seq = Tokens.matchAll isAllowedChar seq

let inline private tryDecode (seq: byte ReadOnlySequence) =
    if seq.Length > int64 MaxRequestTargetSize then
        Error HttpStatusCode.RequestUriTooLong
    elif not (isRequestTargetSequence seq) then
        Error HttpStatusCode.BadRequest
    else
        Ok <| String.Create(int seq.Length, seq, Tokens.collectCharsTo)

let tryParse (method: HttpMethod) (seq: byte ReadOnlySequence) : Result<string, HttpStatusCode> =
    match tryDecode seq with
    | Error status -> Error status
    | Ok "*" when method <> HttpMethod.Options -> Error HttpStatusCode.BadRequest
    | Ok target -> Ok target
