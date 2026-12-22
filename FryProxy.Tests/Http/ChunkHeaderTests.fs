module FryProxy.Tests.Http.ChunkHeaderTests

open System
open System.Buffers
open System.IO
open System.IO.Pipelines
open System.Text
open NUnit.Framework
open FryProxy.Http
open FryProxy.IO
open FryProxy.IO.BufferedParser

let private ascii (value: string) = Encoding.ASCII.GetBytes value

let private decodeSizeCases =
    let tc name (input: string) (expected: uint64 voption) =
        TestCaseData(ascii input).Returns(expected).SetName(name)

    [ tc "zero chunk size" "0" (ValueSome 0UL)
      tc "uppercase hexadecimal chunk size" "F" (ValueSome 15UL)
      tc "mixed-case hexadecimal chunk size" "aF" (ValueSome 175UL)
      tc "maximum uint64 chunk size" "FFFFFFFFFFFFFFFF" (ValueSome UInt64.MaxValue)
      tc "empty chunk size" "" ValueNone
      tc "non-hexadecimal chunk size" "G" ValueNone
      tc "non-hexadecimal byte after valid digit" "1G" ValueNone
      tc "chunk size overflows uint64" "10000000000000000" ValueNone ]

[<TestCaseSource(nameof decodeSizeCases)>]
let testTryDecodeSize (bytes: byte array) =
    ChunkHeader.tryDecodeSize (ReadOnlySequence bytes)

let private tryParseCases =
    let tc name (line: string) (expected: ChunkHeader voption) =
        TestCaseData(ascii line).Returns(expected).SetName(name)

    let pass name line size extensions =
        tc name line (ValueSome { Size = size; Extensions = extensions })

    let fail name line = tc name line ValueNone

    [ pass "zero chunk size with CRLF" "0\r\n" 0UL []
      pass "mixed-case hexadecimal size with LF" "aF\n" 175UL []
      pass "maximum uint64 chunk size" "FFFFFFFFFFFFFFFF\n" UInt64.MaxValue []
      pass "extension name without value" "5;flag\r\n" 5UL [ "flag" ]
      pass "multiple token extensions" "5;name=value;flag\n" 5UL [ "name=value"; "flag" ]
      pass "whitespace before extension delimiters" "5 \t;flag \t;name=value\n" 5UL [ "flag"; "name=value" ]
      pass "empty quoted extension value" "1;note=\"\"\n" 1UL [ "note=\"\"" ]

      pass "whitespace and quoted semicolon with escaped quote"
      <|| ("5 \t; \tname \t= \tvalue \t; note=\"a;b\\\"c\"\r\n", 5UL)
      <| [ "name \t= \tvalue"; "note=\"a;b\\\"c\"" ]

      fail "empty header" "\n"
      fail "non-hexadecimal size" "G\n"
      fail "trailing whitespace after size without extensions" "5 \t\r\n"
      fail "uint64 size overflow" "10000000000000000\r\n"
      fail "missing extension name" "5;\n"
      fail "missing extension after delimiter" "5;flag;\n"
      fail "invalid extension name character" "5;bad@name\n"
      fail "missing token extension value" "5;name=\n"
      fail "unterminated quoted extension value" "5;name=\"value\n"
      fail "control byte in quoted extension value" "5;name=\"bad\u0001value\"\n"
      fail "trailing data after quoted value" "5;name=\"value\"tail\n"
      fail "trailing data after extension" "5;flag extra\n"
      fail "trailing whitespace after final extension" "5;flag \t\n"
      fail "trailing bytes after line break" "5\nextra"
      fail "missing line break" "5\r" ]

[<TestCaseSource(nameof tryParseCases)>]
let testTryParse (bytes: byte array) =
    ChunkHeader.tryParse (ReadOnlySequence bytes)

[<TestCase("5;name=value\r\n", ExpectedResult = "5;name=value")>]
let testEncodeParsedHeader (line: string) =
    ChunkHeader.tryParse (ReadOnlySequence(ascii line))
    |> ValueOption.get
    |> ChunkHeader.encode

let private encodeToPipeCases =
    let tc name (header: ChunkHeader) (expected: string) =
        TestCaseData(header, expected).SetName(name)

    [ tc "zero size without extensions" { Size = 0UL; Extensions = [] } "0\r\n"
      tc "hexadecimal size with one extension" { Size = 175UL; Extensions = [ "name=value" ] } "AF;name=value\r\n"
      
      tc "maximum size with multiple UTF-8 extensions"
      <| { Size = UInt64.MaxValue; Extensions = [ "name=value"; "label=café" ] }
      <| "FFFFFFFFFFFFFFFF;name=value;label=café\r\n" ]

[<TestCaseSource(nameof encodeToPipeCases)>]
let testEncodeToPipe (header: ChunkHeader) (expected: string) =
    task {
        use stream = new MemoryStream()
        let writer = PipeWriter.Create(stream, StreamPipeWriterOptions(leaveOpen = true))

        ChunkHeader.encodeToPipe header writer
        let! _ = writer.FlushAsync()

        writer.Complete()
        Assert.That(Encoding.UTF8.GetString(stream.ToArray()), Is.EqualTo(expected))
    }

let private parseChunkHeaderCases =
    [ TestCaseData("5;name=value\r\n")
          .Returns({ Size = 5UL; Extensions = [ "name=value" ] })
          .SetName("CRLF chunk header")
      TestCaseData("0\n").Returns({ Size = 0UL; Extensions = [] }).SetName("LF zero-size chunk header") ]

[<TestCaseSource(nameof parseChunkHeaderCases)>]
let testParseChunkHeader (input: string) =
    task {
        use stream = new MemoryStream(ascii input, false)
        let connection = StreamPipe.Borrow(stream) :> IConnection

        return! Parser.run connection.Reader Parse.chunkHeader
    }
