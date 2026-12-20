module FryProxy.Tests.Http.RequestLineTests

open System
open System.Buffers
open System.Net.Http
open System.Text
open FsUnit
open NUnit.Framework
open FryProxy.Http

let private parseCases =
    let tc name (bytes: byte array) (expected: RequestLine voption) =
        TestCaseData(bytes).Returns(expected).SetName(name)

    let ascii (line: string) = Encoding.ASCII.GetBytes line

    let expected (method: string) target (version: string) =
        ValueSome(RequestLine.create (Version.Parse version) (HttpMethod.Parse method) target)

    let pass name line method target version =
        tc name (ascii line) (expected method target version)

    let fail name value = tc name (ascii value) ValueNone

    let longWhitespaceLine =
        "GET" + String(' ', 128) + "/items" + String('\t', 128) + "HTTP/1.1\r\n"

    [ pass "basic request line" "GET / HTTP/1.1\r\n" "GET" "/" "1.1"
      pass "LF line ending" "GET / HTTP/1.1\n" "GET" "/" "1.1"
      pass "OPTIONS asterisk-form" "OPTIONS * HTTP/1.1\r\n" "OPTIONS" "*" "1.1"
      pass "repeated and mixed whitespace" "GET \t  /items  \tHTTP/1.1\r\n" "GET" "/items" "1.1"
      pass "long whitespace runs" longWhitespaceLine "GET" "/items" "1.1"

      fail "empty request line" ""
      fail "leading whitespace" " GET / HTTP/1.1\r\n"
      fail "missing target" "GET   HTTP/1.1\r\n"
      fail "missing field separator" "GET /HTTP/1.1\r\n"
      fail "invalid method" "G@T / HTTP/1.1\r\n"
      fail "invalid request-target" "GET /items#fragment HTTP/1.1\r\n"
      fail "invalid HTTP version" "GET / HTTP/1.x\r\n"
      fail "trailing whitespace" "GET / HTTP/1.1 \r\n"
      fail "bare CR line ending" "GET / HTTP/1.1\r"
      fail "missing line ending" "GET / HTTP/1.1"
      fail "trailing bytes" "GET / HTTP/1.1\r\nextra" ]

[<TestCaseSource(nameof parseCases)>]
let testTryParse (bytes: byte array) =
    RequestLine.tryParse (ReadOnlySequence(bytes))

[<TestCase("GET", "/", "1.0", ExpectedResult = "GET / HTTP/1.0")>]
[<TestCase("OPTIONS", "*", "1.1", ExpectedResult = "OPTIONS * HTTP/1.1")>]
[<TestCase("POST", "/checkout/", "1.1", ExpectedResult = "POST /checkout/ HTTP/1.1")>]
[<TestCase("CONNECT", "google.com:80", "1.1", ExpectedResult = "CONNECT google.com:80 HTTP/1.1")>]
[<TestCase("DELETE", "http://google.com", "1.1", ExpectedResult = "DELETE http://google.com HTTP/1.1")>]
[<TestCase("HEAD",
           "google.com/search?q=hello+world",
           "1.1",
           ExpectedResult = "HEAD google.com/search?q=hello+world HTTP/1.1")>]
let testEncode (methodName: string) (target: string) (version: string) =
    RequestLine.create (Version.Parse version) (HttpMethod.Parse methodName) target
    |> StartLine.encode

let private invalidArguments =
    seq {
        yield TestCaseData(Version(1, 1), HttpMethod.Get, null)
        yield TestCaseData(null, HttpMethod.Get, "http://gexample.com")
    }

[<TestCaseSource(nameof invalidArguments)>]
let testCreateFailure (version: Version) (method: HttpMethod) (uri: string) =
    (fun () -> RequestLine.create version method uri)
    |> should throw typeof<ArgumentNullException>
