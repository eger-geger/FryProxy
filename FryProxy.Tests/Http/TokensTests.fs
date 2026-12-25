module FryProxy.Tests.Http.TokensTests

open System.Buffers
open System.Text
open NUnit.Framework
open FryProxy.Http
open FsUnitTyped

let ascii (value: string) = Encoding.ASCII.GetBytes value

let private parseDigitCases =
    let tc name (value: byte) (expected: byte voption) =
        TestCaseData(value).Returns(expected).SetName(name)

    [ tc "zero digit" '0'B (ValueSome 0uy)
      tc "middle digit" '5'B (ValueSome 5uy)
      tc "nine digit" '9'B (ValueSome 9uy)

      tc "byte below digit range" '/'B ValueNone
      tc "byte above digit range" ':'B ValueNone
      tc "non-ASCII byte" 0x80uy ValueNone ]

[<TestCaseSource(nameof parseDigitCases)>]
let testParseDigit (value: byte) = Tokens.parseDigit value

let private parseHexDigitCases =
    let tc name (value: byte) (expected: byte voption) =
        TestCaseData(value).Returns(expected).SetName(name)

    [ tc "zero hexadecimal digit" '0'B (ValueSome 0uy)
      tc "nine hexadecimal digit" '9'B (ValueSome 9uy)
      tc "middle uppercase hexadecimal digit" 'B'B (ValueSome 11uy)
      tc "maximum uppercase hexadecimal digit" 'F'B (ValueSome 15uy)
      tc "minimum lowercase hexadecimal digit" 'a'B (ValueSome 10uy)
      tc "maximum lowercase hexadecimal digit" 'f'B (ValueSome 15uy)

      tc "byte below decimal digit range" '/'B ValueNone
      tc "byte above decimal digit range" ':'B ValueNone
      tc "byte below uppercase hexadecimal range" '@'B ValueNone
      tc "byte above uppercase hexadecimal range" 'G'B ValueNone
      tc "byte below lowercase hexadecimal range" '`'B ValueNone
      tc "byte above lowercase hexadecimal range" 'g'B ValueNone
      tc "non-ASCII hexadecimal byte" 0x80uy ValueNone ]

[<TestCaseSource(nameof parseHexDigitCases)>]
let testTryParseHexDigit (value: byte) = Tokens.tryParseHexDigit value

let private tokenSequenceCases =
    let tc name (bytes: byte array) (expected: bool) =
        TestCaseData(bytes).Returns(expected).SetName(name)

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
let testIsTokenSequence (bytes: byte array) =
    Tokens.isTokenSequence (ReadOnlySequence bytes)

[<TestCase("", ExpectedResult = "")>]
[<TestCase(" ", ExpectedResult = "")>]
[<TestCase("\t \t", ExpectedResult = "")>]
[<TestCase("text", ExpectedResult = "text")>]
[<TestCase("text \t ", ExpectedResult = "text")>]
[<TestCase(" text \t", ExpectedResult = " text")>]
[<TestCase("text\r\n", ExpectedResult = "text\r\n")>]
let testTrimSuffixWhile (input: string) =
    Tokens.trimSuffixWhile (fun v -> v = ' 'B || v = '\t'B) (ReadOnlySequence(ascii input))
    |> fun result -> Encoding.ASCII.GetString(result.ToArray())

[<TestCase("", '\n'B, ExpectedResult = "")>]
[<TestCase("text", '\n'B, ExpectedResult = "text")>]
[<TestCase("text\n", '\n'B, ExpectedResult = "text")>]
[<TestCase("text\n\n", '\n'B, ExpectedResult = "text\n")>]
let testTrimSuffixByte (input: string) (suffix: byte) =
    Tokens.trimSuffixByte suffix (ReadOnlySequence(ascii input))
    |> fun result -> Encoding.ASCII.GetString(result.ToArray())

[<TestCase("", ExpectedResult = "")>]
[<TestCase("text", ExpectedResult = "text")>]
[<TestCase("text\n", ExpectedResult = "text")>]
[<TestCase("text\r\n", ExpectedResult = "text")>]
[<TestCase("text\r", ExpectedResult = "text\r")>]
[<TestCase("text\n\n", ExpectedResult = "text\n")>]
let testTrimLineBreak (input: string) =
    Tokens.trimLineBreak (ReadOnlySequence(ascii input))
    |> fun result -> Encoding.ASCII.GetString(result.ToArray())

[<TestCase("", ExpectedResult = true)>]
[<TestCase(" ", ExpectedResult = true)>]
[<TestCase("text", ExpectedResult = false)>]
[<TestCase("\t\n\v\f\r", ExpectedResult = true)>]
[<TestCase(" \t\n\v\f\r ", ExpectedResult = true)>]
[<TestCase(" \ttext\r\n", ExpectedResult = false)>]
let testIsBlank (input: string) =
    Tokens.isBlank (ReadOnlySequence(ascii input))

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

[<TestCase("", ExpectedResult = false)>]
[<TestCase("GET/items", ExpectedResult = false)>]
let testTryReadToWhitespaceWithoutSeparator (input: string) =
    let mutable reader = SequenceReader(ReadOnlySequence(ascii input))
    let mutable field = ReadOnlySequence.Empty

    Tokens.tryReadToWhitespace (&field, &reader)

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

[<TestCase("", ExpectedResult = false)>]
[<TestCase("\r", ExpectedResult = false)>]
[<TestCase("HTTP/1.1", ExpectedResult = false)>]
let testTryReadToLineBreakWithoutLineBreak (input: string) =
    let mutable reader = SequenceReader(ReadOnlySequence(ascii input))
    let mutable line = ReadOnlySequence.Empty

    Tokens.tryReadToLineBreak (&line, &reader)
