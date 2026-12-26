module FryProxy.Tests.Http.VersionTests

open System
open System.Buffers
open FryProxy.Http
open NUnit.Framework

let ascii (str: string) = Text.Encoding.ASCII.GetBytes str

let private encodeCases =
    [ TestCaseData(HTTP10).Returns(ascii "HTTP/1.0")
      TestCaseData(HTTP2).Returns(ascii "HTTP/2.0") ]

[<TestCaseSource(nameof encodeCases)>]
let testEncode (version: HttpVersion) =
    let destination = Array.zeroCreate<byte> Version.BinarySize
    Version.encode version (destination.AsSpan()) |> ignore
    destination

let private accessorCases =
    [ TestCaseData(HTTP10).Returns((1uy, 0uy)).SetName("1.0")
      TestCaseData(HTTP11).Returns((1uy, 1uy)).SetName("1.1")
      TestCaseData(HTTP2).Returns((2uy, 0uy)).SetName("2.0") ]

[<TestCaseSource(nameof accessorCases)>]
let testMajorAndMinor (version: HttpVersion) : byte * byte =
    Version.major version, Version.minor version


let private decodeCases =
    let tc name (bytes: byte array) (expected: HttpVersion voption) =
        TestCaseData(ReadOnlySequence(bytes)).Returns(expected).SetName(name)

    let pass (name: string) (value: string) (expected: HttpVersion) =
        tc name (ascii value) (ValueSome expected)

    let fail (name: string) (bytes: byte array) = tc name bytes ValueNone

    [ pass "HTTP version 1.0" "1.0" HTTP10
      pass "HTTP version 1.1" "1.1" HTTP11
      pass "HTTP version 2.0" "2.0" HTTP2
      pass "other single-digit version" "9.9" (Version.create 9uy 9uy)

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
let testTryDecode (bytes: ReadOnlySequence<byte>) = Version.tryDecode bytes

let private parseStringCases =
    [ TestCaseData("0.0").Returns(Version.create 0uy 0uy)
      TestCaseData("1.1").Returns(HTTP11)
      TestCaseData("9.9").Returns(Version.create 9uy 9uy) ]

[<TestCaseSource(nameof parseStringCases)>]
let testParseString (value: string) = Version.parseString value

[<TestCase("")>]
[<TestCase("1.x")>]
[<TestCase("1.10")>]
let testParseStringRejectsInvalidValues (value: string) =
    Assert.Throws<FormatException>(fun () -> Version.parseString value |> ignore)
    |> ignore

let private parseCases =
    let tc name (bytes: byte array) (expected: HttpVersion voption) =
        TestCaseData(ReadOnlySequence(bytes)).Returns(expected).SetName(name)

    let pass (name: string) (value: string) (expected: HttpVersion) =
        tc name (Text.Encoding.ASCII.GetBytes value) (ValueSome expected)

    let fail (name: string) (value: string) =
        tc name (Text.Encoding.ASCII.GetBytes value) ValueNone

    [ pass "HTTP/1.0" "HTTP/1.0" HTTP10
      pass "HTTP/1.1" "HTTP/1.1" HTTP11
      pass "HTTP/2.0" "HTTP/2.0" HTTP2
      pass "other single-digit version" "HTTP/9.9" (Version.create 9uy 9uy)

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
let testTryParse (bytes: ReadOnlySequence<byte>) = Version.tryParse bytes
