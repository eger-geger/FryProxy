module FryProxy.Tests.Http.ProtocolTests

open System
open System.Buffers
open FryProxy.Http
open NUnit.Framework

let ascii (str: string) = Text.Encoding.ASCII.GetBytes str

let private encodeCases =
    [ TestCaseData(Protocol.Http10).Returns(ascii "HTTP/1.0")
      TestCaseData(Protocol.Http2).Returns(ascii "HTTP/2.0") ]

[<TestCaseSource(nameof encodeCases)>]
let testEncodeVersion (version: Version) =
    let destination = Array.zeroCreate<byte> Protocol.binaryVersionSize
    Protocol.encodeVersion version (destination.AsSpan()) |> ignore
    destination


let private decodeCases =
    let tc name (bytes: byte array) (expected: Version voption) =
        TestCaseData(ReadOnlySequence(bytes)).Returns(expected).SetName(name)

    let pass (name: string) (value: string) (expected: Version) =
        tc name (ascii value) (ValueSome expected)

    let fail (name: string) (bytes: byte array) = tc name bytes ValueNone

    [ pass "HTTP version 1.0" "1.0" Protocol.Http10
      pass "HTTP version 1.1" "1.1" Protocol.Http11
      pass "HTTP version 2.0" "2.0" Protocol.Http2
      pass "other single-digit version" "9.9" (Version(9, 9))

      fail "empty version" [||]
      fail "one-byte version" [| byte '1' |]
      fail "missing minor version" (ascii "1.")
      fail "missing separator" (ascii "10")
      fail "multi-digit major version" (ascii "10.0")
      fail "multi-digit minor version" (ascii "1.10")
      fail "non-digit major version" (ascii "a.1")
      fail "non-digit minor version" (ascii "1.a")
      fail "trailing version byte" (ascii "1.1x")
      fail "non-ASCII version byte" [| byte '1'; byte '.'; 255uy |] ]

[<TestCaseSource(nameof decodeCases)>]
let testTryDecode (bytes: ReadOnlySequence<byte>) = Protocol.tryDecode bytes

let private parseCases =
    let tc name (bytes: byte array) (expected: Version voption) =
        TestCaseData(ReadOnlySequence(bytes)).Returns(expected).SetName(name)

    let pass (name: string) (value: string) (expected: Version) =
        tc name (Text.Encoding.ASCII.GetBytes value) (ValueSome expected)

    let fail (name: string) (value: string) =
        tc name (Text.Encoding.ASCII.GetBytes value) ValueNone

    [ pass "HTTP/1.0" "HTTP/1.0" Protocol.Http10
      pass "HTTP/1.1" "HTTP/1.1" Protocol.Http11
      pass "HTTP/2.0" "HTTP/2.0" Protocol.Http2
      pass "other single-digit version" "HTTP/9.9" (Version(9, 9))

      fail "empty protocol" ""
      fail "missing HTTP name" "/1.1"
      fail "missing slash" "HTTP1.1"
      fail "lowercase HTTP name" "http/1.1"
      fail "missing version" "HTTP/"
      fail "incomplete version" "HTTP/1."
      fail "multi-digit version component" "HTTP/10.1"
      fail "non-digit version" "HTTP/a.1"
      fail "trailing version byte" "HTTP/1.1x"
      fail "trailing protocol byte" "HTTP/1.1 " ]

[<TestCaseSource(nameof parseCases)>]
let testTryParse (bytes: ReadOnlySequence<byte>) = Protocol.tryParse bytes
