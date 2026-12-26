module FryProxy.Tests.Http.ParseHeaderTests

open System
open System.IO
open System.Text
open System.Net.Http
open System.Threading.Tasks
open FryProxy.Http
open FryProxy.IO
open FryProxy.IO.BufferedParser
open NUnit.Framework

let validHeaders =
    let tc (lines: string seq) (method: string) uri version headers =
        let line =
            RequestLine.create
            <||| (Version.parseString version, HttpMethod.Parse(method), uri)

        let fields = Seq.map ((<||) Field.create) headers

        TestCaseData(lines, ExpectedResult = { RequestLine = line; Fields = List.ofSeq fields })


    seq {
        yield
            tc [ "POST google.com HTTP/1.1"; "" ] <||| ("POST", "google.com", "1.1")
            <| List.empty

        yield tc [ "GET \t  / HTTP/1.1"; "" ] <||| ("GET", "/", "1.1") <| List.empty

        yield
            tc [ "GET / HTTP/1.1"; "Accept: application/json"; "" ] <||| ("GET", "/", "1.1")
            <| [ "Accept", "application/json" ]

        yield
            tc [ "GET / HTTP/1.1"; "Accept: "; " application/json"; "" ]
            <||| ("GET", "/", "1.1")
            <| [ "Accept", "application/json" ]

        yield
            tc [ "GET / HTTP/1.1"; "Accept: application/json"; "   , application/xml"; "" ]
            <||| ("GET", "/", "1.1")
            <| [ "Accept", "application/json , application/xml" ]

        yield
            tc
                [ "GET / HTTP/1.1"
                  "Accept: application/json"
                  " , application/xml"
                  "Accept-Encoding: gzip, deflate, br"
                  "" ]
            <||| ("GET", "/", "1.1")
            <| [ "Accept", "application/json , application/xml"
                 "Accept-Encoding", "gzip, deflate, br" ]

        yield
            tc
                [ "GET / HTTP/1.1"
                  "Accept: application/json"
                  " , application/xml"
                  "Accept-Encoding: gzip"
                  " ,deflate ,br"
                  "" ]
            <||| ("GET", "/", "1.1")
            <| [ "Accept", "application/json , application/xml"
                 "Accept-Encoding", "gzip ,deflate ,br" ]

        yield
            tc
            <| [ "GET https://google.com/ HTTP/1.1"
                 "Accept: text/html,application/xml"
                 "Accept-Encoding: gzip, deflate, br"
                 "User-Agent: Chrome/88.0.4324.146"
                 "" ]
            <||| ("GET", "https://google.com/", "1.1")
            <| [ "Accept", "text/html,application/xml"
                 "Accept-Encoding", "gzip, deflate, br"
                 "User-Agent", "Chrome/88.0.4324.146" ]
    }

[<TestCaseSource(nameof validHeaders)>]
let testSucceeds (lines: seq<string>) =
    let bytes = String.Join(Tokens.CRLF, lines) |> Encoding.ASCII.GetBytes

    task {
        use stream = new MemoryStream(bytes)
        let buffer = StreamPipe.Borrow(stream) :> IConnection

        return! Parser.run buffer.Reader Parse.requestHeader
    }

let invalidHeader: string list seq =
    seq {
        yield []
        yield [ "" ]
        yield [ "GET / " ]
        yield [ "Accept: text/html,application/xml" ]
        yield [ "GET / HTTP/1.1 Accept: text/html,application/xml" ]
    }

[<TestCaseSource(nameof invalidHeader)>]
let testFails (lines: seq<string>) : Task =
    let bytes = String.Join(Tokens.CRLF, lines) |> Encoding.ASCII.GetBytes

    Assert.ThrowsAsync<ParseError>(fun () ->
        task {
            use stream = new MemoryStream(bytes)
            let buffer = StreamPipe.Borrow(stream) :> IConnection
            let! _ = Parser.run buffer.Reader Parse.requestHeader
            return ()
        })

[<TestCase("\r\n")>]
[<TestCase(" \t\r\n")>]
let testEmptyLineAcceptsWhitespace (line: string) =
    let bytes = Encoding.ASCII.GetBytes(line)

    let buffer = new StreamPipe(new MemoryStream(bytes))

    Parser.run buffer.Reader Parse.emptyLine

[<Test>]
let testEmptyLineRejectsNonWhitespace () : Task =
    let bytes = Encoding.ASCII.GetBytes("x\r\n")

    Assert.ThrowsAsync<ParseError>(fun () ->
        task {
            use buffer = new StreamPipe(new MemoryStream(bytes))
            let! _ = Parser.run buffer.Reader Parse.emptyLine
            return ()
        })
