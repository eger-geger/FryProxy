module FryProxy.Tests.Http.MethodTests

open System
open System.Buffers
open System.Net.Http
open FryProxy.Http
open FsUnitTyped
open NUnit.Framework

let ascii (value: string) = Text.Encoding.ASCII.GetBytes value

let private parseCases =
    let tc name (bytes: byte array) (expected: HttpMethod voption) =
        TestCaseData(bytes, expected).SetName(name)

    let pass name value expected =
        tc name (ascii value) (ValueSome expected)

    let fail name bytes = tc name bytes ValueNone

    [ pass "known uppercase method" "GET" HttpMethod.Get
      pass "lowercase known method" "get" HttpMethod.Get
      pass "64-byte method" (String('A', 64)) (HttpMethod(String('A', 64)))
      pass "extension token punctuation" "X!#$%&'*+-.^_`|~" (HttpMethod("X!#$%&'*+-.^_`|~"))

      fail "empty method" [||]
      fail "control byte" [| 0uy |]
      fail "separator byte" [| 47uy |]
      fail "non-ASCII bytes" [| 195uy; 169uy |]
      fail "method longer than 64 bytes" (Array.create 65 65uy) ]

[<TestCaseSource(nameof parseCases)>]
let testTryParse (bytes: byte array) (expectedMethod: HttpMethod voption) =
    Method.tryParse (ReadOnlySequence(bytes)) |> shouldEqual expectedMethod
