module FryProxy.Tests.Http.StatusLineProps

open System
open System.Buffers
open System.IO
open System.Text
open NUnit.Framework

open FryProxy.Http
open FryProxy.IO
open FryProxy.IO.BufferedParser
open FsUnitTyped

let private ascii (value: string) = Encoding.ASCII.GetBytes value

let private decodeStatusCodeCases =
    let tc name (bytes: byte array) (expected: uint16 voption) =
        TestCaseData(bytes).Returns(expected).SetName(name)

    [ tc "zero status code" (ascii "000") (ValueSome 0us)
      tc "three-digit status code" (ascii "200") (ValueSome 200us)
      tc "maximum status code" (ascii "999") (ValueSome 999us)
      tc "short status code" (ascii "20") ValueNone
      tc "long status code" (ascii "0200") ValueNone
      tc "non-digit status code" (ascii "2x0") ValueNone ]

[<TestCaseSource(nameof decodeStatusCodeCases)>]
let testTryDecodeStatusCode (bytes: byte array) =
    StatusLine.tryDecodeStatusCode (ReadOnlySequence bytes)

let private tryParseCases =
    let tc name (line: byte array) (expected: StatusLine voption) =
        TestCaseData(line).Returns(expected).SetName(name)

    let pass name input (version: string) (code: uint16) (reason: string) =
        tc name (ascii input) (ValueSome { Version = Version.Parse version; Code = code; Reason = reason })

    let fail name input = tc name (ascii input) ValueNone
    let maxLengthReason = String('a', StatusLine.MaxSize - "HTTP/1.1 200 \r\n".Length)

    [ pass "CRLF status line" "HTTP/1.1 200 OK\r\n" "1.1" 200us "OK"
      pass "LF status line" "HTTP/1.0 404 Not Found\n" "1.0" 404us "Not Found"
      pass "empty reason phrase" "HTTP/1.1 204 \r\n" "1.1" 204us ""
      pass "whitespace between fields" "HTTP/1.1 \t200   OK\r\n" "1.1" 200us "OK"
      pass "tab in reason phrase" "HTTP/1.1 200 OK\tplease\r\n" "1.1" 200us "OK\tplease"
      pass "status line at maximum length" $"HTTP/1.1 200 {maxLengthReason}\r\n" "1.1" 200us maxLengthReason

      fail "empty status line" ""
      fail "leading whitespace" " HTTP/1.1 200 OK\r\n"
      fail "missing status code" "HTTP/1.1 \r\n"
      fail "missing status code separator" "HTTP/1.1 200\r\n"
      fail "invalid HTTP version" "HTTP/1.x 200 OK\r\n"
      fail "short status code" "HTTP/1.1 20 OK\r\n"
      fail "long status code" "HTTP/1.1 0200 OK\r\n"
      fail "non-digit status code" "HTTP/1.1 2x0 OK\r\n"
      fail "control in reason phrase" "HTTP/1.1 200 O\u0001K\r\n"
      fail "DEL in reason phrase" "HTTP/1.1 200 O\u007fK\r\n"
      fail "bare CR line ending" "HTTP/1.1 200 OK\r"
      fail "missing line ending" "HTTP/1.1 200 OK"
      fail "trailing bytes" "HTTP/1.1 200 OK\r\nextra"
      fail "status line over maximum length" $"HTTP/1.1 200 {maxLengthReason}a\r\n" ]

[<TestCaseSource(nameof tryParseCases)>]
let testTryParse (bytes: byte array) =
    StatusLine.tryParse (ReadOnlySequence bytes)

[<TestCase("HTTP/1.1 200 OK\r\n", "1.1", 200, "OK")>]
[<TestCase("HTTP/1.0 404 Not Found\n", "1.0", 404, "Not Found")>]
let testParseStatusLine (input: string) (version: string) (code: int) (reason: string) =
    task {
        use stream = new MemoryStream(ascii input, false)
        let connection = StreamPipe.Borrow(stream) :> IConnection

        let expected =
            { Version = Version.Parse version; Code = uint16 code; Reason = reason }

        let! actual = Parser.run connection.Reader Parse.statusLine

        return actual |> shouldEqual expected
    }

[<TestCase(200, "OK")>]
[<TestCase(404, "Not Found")>]
let testCreateDefault (code: int) (reason: string) =
    StatusLine.createDefault (uint16 code)
    |> shouldEqual
    <| { Version = Version(1, 1); Code = uint16 code; Reason = reason }
