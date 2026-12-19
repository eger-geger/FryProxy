module FryProxy.Tests.Http.MethodTests

open System
open System.Buffers
open System.Net.Http
open FryProxy.Http
open FsUnitTyped
open NUnit.Framework

let private tryParseMethodCases =
    let tc name (bytes: byte array) (expectedMethod: HttpMethod voption) =
        TestCaseData(bytes, expectedMethod).SetName(name)

    let ascii (value: string) = Text.Encoding.ASCII.GetBytes value
    let maxLengthMethod = String('A', 64)

    [ tc "known uppercase method" (ascii "GET") (ValueSome HttpMethod.Get)
      tc "lowercase known method" (ascii "get") (ValueSome HttpMethod.Get)
      tc "extension token punctuation" (ascii "X!#$%&'*+-.^_`|~") (ValueSome(HttpMethod("X!#$%&'*+-.^_`|~")))
      tc "64-byte method" (ascii maxLengthMethod) (ValueSome(HttpMethod(maxLengthMethod)))
      tc "empty method" [||] ValueNone
      tc "method longer than 64 bytes" (Array.create 65 65uy) ValueNone
      tc "control byte" [| 0uy |] ValueNone
      tc "separator byte" [| 47uy |] ValueNone
      tc "non-ASCII bytes" [| 195uy; 169uy |] ValueNone ]

[<TestCaseSource(nameof tryParseMethodCases)>]
let testTryParseMethod (bytes: byte array) (expectedMethod: HttpMethod voption) =
    Method.tryParseMethod (ReadOnlySequence<byte>(ReadOnlyMemory<byte>(bytes)))
    |> shouldEqual expectedMethod
