module FryProxy.Tests.Http.TokensTests

open System.Buffers
open System.Text
open NUnit.Framework
open FryProxy.Http
open FsUnitTyped

let ascii (value: string) = Encoding.ASCII.GetBytes value

let private parseDigitCases =
    let tc name (value: byte) (expected: byte voption) =
        TestCaseData(value, expected).SetName(name)

    [ tc "zero digit" '0'B (ValueSome 0uy)
      tc "middle digit" '5'B (ValueSome 5uy)
      tc "nine digit" '9'B (ValueSome 9uy)

      tc "byte below digit range" '/'B ValueNone
      tc "byte above digit range" ':'B ValueNone
      tc "non-ASCII byte" 0x80uy ValueNone ]

[<TestCaseSource(nameof parseDigitCases)>]
let testParseDigit (value: byte) (expected: byte voption) =
    Tokens.parseDigit value |> shouldEqual expected

let private tokenSequenceCases =
    let tc name (bytes: byte array) (expected: bool) =
        TestCaseData(bytes, expected).SetName(name)

    let tokenCharacters =
        "abcdefghijklmnopqrstuvwxyz"
        + "ABCDEFGHIJKLMNOPQRSTUVWXYZ"
        + "0123456789"
        + "!#$%&'*+-.^_`|~"

    [ tc "empty sequence" (ascii "") true
      tc "all token characters" (ascii tokenCharacters) true

      tc "space" (ascii "a b") false
      tc "separator" (ascii "a/b") false
      tc "non-ASCII byte" [| 0x80uy |] false ]

[<TestCaseSource(nameof tokenSequenceCases)>]
let testIsTokenSequence (bytes: byte array) (expected: bool) =
    Tokens.isTokenSequence (ReadOnlySequence bytes) |> shouldEqual expected

[<TestCase("GET /items", "GET", "/items")>]
[<TestCase("GET\t/items", "GET", "/items")>]
[<TestCase("GET \t  /items", "GET", "/items")>]
let testTryReadToWS (input: string) (expectedField: string) (expectedRemaining: string) =
    let mutable reader = SequenceReader(ReadOnlySequence(ascii input))
    let mutable field = ReadOnlySequence.Empty

    Tokens.tryReadToWhitespace (&field, &reader) |> shouldEqual true
    Encoding.ASCII.GetString(field.ToArray()) |> shouldEqual expectedField

    Encoding.ASCII.GetString(reader.UnreadSequence.ToArray())
    |> shouldEqual expectedRemaining

[<TestCase("")>]
[<TestCase("GET/items")>]
let testTryReadToWhitespaceWithoutSeparator (input: string) =
    let mutable reader = SequenceReader(ReadOnlySequence(ascii input))
    let mutable field = ReadOnlySequence.Empty

    Tokens.tryReadToWhitespace (&field, &reader) |> shouldEqual false

[<TestCase("\n", "", "")>]
[<TestCase("HTTP/1.1\n", "HTTP/1.1", "")>]
[<TestCase("HTTP/1.1\r\n", "HTTP/1.1", "")>]
[<TestCase("HTTP/1.1\r\nnext", "HTTP/1.1", "next")>]
let testTryReadToLineBreak (input: string) (expectedLine: string) (expectedSuffix: string) =
    let bytes = Encoding.ASCII.GetBytes input
    let mutable reader = SequenceReader(ReadOnlySequence(bytes))
    let mutable line = ReadOnlySequence.Empty

    Tokens.tryReadToLineBreak (&line, &reader) |> shouldEqual true
    Encoding.ASCII.GetString(line.ToArray()) |> shouldEqual expectedLine

    Encoding.ASCII.GetString(reader.UnreadSequence.ToArray())
    |> shouldEqual expectedSuffix

[<TestCase("")>]
[<TestCase("\r")>]
[<TestCase("HTTP/1.1")>]
let testTryReadToLineBreakWithoutLineBreak (input: string) =
    let mutable reader = SequenceReader(ReadOnlySequence(ascii input))
    let mutable line = ReadOnlySequence.Empty

    Tokens.tryReadToLineBreak (&line, &reader) |> shouldEqual false
