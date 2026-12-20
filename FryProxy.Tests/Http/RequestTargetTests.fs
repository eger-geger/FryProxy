module FryProxy.Tests.Http.RequestTargetTests

open System
open System.Buffers
open System.Net
open System.Net.Http
open NUnit.Framework
open FryProxy.Http
open FsUnitTyped


let private parseCases =
    let tc name (method: HttpMethod) (target: byte array) (expected: Result<string, HttpStatusCode>) =
        TestCaseData(method, ReadOnlySequence(target), expected).SetName(name)

    let badRequest name method target =
        tc name method target (Error HttpStatusCode.BadRequest)

    let ok name method target =
        tc name method target (Ok(Text.Encoding.ASCII.GetString target))

    let ascii (target: string) = Text.Encoding.ASCII.GetBytes target
    let maxTarget = "/" + String('a', RequestTarget.MaxRequestTargetSize - 1)
    let tooLongTarget = "/" + String('a', RequestTarget.MaxRequestTargetSize)

    [ ok "origin form" HttpMethod.Get (ascii "/items")
      ok "origin form query and escapes" HttpMethod.Post (ascii "/items?q=a%20b")
      ok "absolute form" HttpMethod.Get (ascii "http://example.com/items?q=1")
      ok "absolute URI with scheme" HttpMethod.Get (ascii "example.com:443")
      ok "asterisk form for OPTIONS" HttpMethod.Options (ascii "*")
      ok "target at maximum size" HttpMethod.Get (ascii maxTarget)

      badRequest "space in target" HttpMethod.Get (ascii "/bad path")
      badRequest "tab in target" HttpMethod.Get (ascii "/bad\tpath")
      badRequest "control character in target" HttpMethod.Get [| 47uy; 1uy |]
      badRequest "DEL control character in target" HttpMethod.Get [| 47uy; 127uy |]
      badRequest "fragment in target" HttpMethod.Get (ascii "/items#fragment")
      badRequest "non-ASCII target" HttpMethod.Get [| 47uy; 255uy |]
      badRequest "non-ASCII target at upper boundary" HttpMethod.Get [| 47uy; 128uy |]
      badRequest "asterisk form for GET" HttpMethod.Get (ascii "*")

      tc "target over maximum size" HttpMethod.Get (ascii tooLongTarget) (Error HttpStatusCode.RequestUriTooLong) ]

[<TestCaseSource(nameof parseCases)>]
let testTryParse (method: HttpMethod, target: ReadOnlySequence<byte>, expected: Result<string, HttpStatusCode>) =
    RequestTarget.tryParse method target |> shouldEqual expected
