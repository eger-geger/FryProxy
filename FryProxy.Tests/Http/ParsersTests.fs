namespace FryProxy.Tests.Http

open System
open System.Linq
open System.Net
open System.Net.Sockets
open System.Text

open System.Threading
open System.Threading.Tasks
open FryProxy.IO
open FryProxy.IO.BufferedParser

open FsUnit
open NUnit.Framework

[<CancelAfter(5000)>]
[<Parallelizable(ParallelScope.Fixtures)>]
type ParsersTests() =

    let utf8line =
        Parser.decodeThrough '\n'B (fun seq -> UTF8Encoding.UTF8.GetString(&seq))

    let listener = new TcpListener(IPAddress.Loopback, 0)

    let lines =
        [ "Lorem ipsum dolor sit amet, consectetur adipiscing elit."
          "Donec fringilla nisl vitae mauris posuere, eu lacinia elit tempor."
          "Duis dapibus mauris at turpis ornare tristique."
          "     " ]

    let addNewLine s = s + "\n"

    let newConnection () =
        let socket = new Socket(SocketType.Stream, ProtocolType.Tcp)
        socket.Connect(listener.LocalEndpoint)
        StreamPipe.Transfer(new NetworkStream(socket, true))

    let wordCount (str: string) = str.Trim().Split().Length

    let parseWordCount: BufferedParser.Parser<_> = utf8line |> Parser.map wordCount

    let sentenceParser =
        bufferedParser {
            let! line = utf8line

            if not (String.IsNullOrWhiteSpace line) then
                return line
            else
                return! Parser.failed "Empty string"
        }

    let takeHeadN n (acc: int voption) : struct (int * string) voption Parser =
        let acc' = acc |> ValueOption.defaultValue 0 |> (+) 1

        if acc' > n then
            Parser.unit ValueNone
        else
            bufferedParser {
                let! line = utf8line |> Parser.commit
                return ValueSome struct (acc', line)
            }

    let handleRequest (client: TcpClient) =
        let bytes =
            lines |> List.map addNewLine |> String.concat "" |> Encoding.UTF8.GetBytes

        task {
            use client = client
            use stream = client.GetStream()

            try
                do! stream.WriteAsync(bytes)
            with
            | :? SocketException as ex when ex.SocketErrorCode = SocketError.TimedOut -> ()
            | err -> TestContext.Error.WriteLine($"client error: {err}")
        }

    [<OneTimeSetUp>]
    member _.StartListener() =
        listener.Start()

        task {
            while listener.Server.IsBound do
                let! client = listener.AcceptTcpClientAsync()

                handleRequest client |> ignore
        }
        |> ignore

    [<OneTimeTearDown>]
    member _.StopListener() = listener.Dispose()

    [<Test>]
    member _.testUnit() =
        task {
            use cnx = newConnection ()

            let! one = (Parser.unit 1) |> Parser.run cnx.Reader

            one |> should equal 1
        }

    [<Test>]
    member _.testParseBuffer() =
        task {
            use cnx = newConnection ()

            let! firstLine = Parser.run cnx.Reader utf8line
            let! secondLine = Parser.run cnx.Reader utf8line
            let! thirdLine = Parser.run cnx.Reader utf8line
            let! blankLine = Parser.run cnx.Reader utf8line

            firstLine |> should equal (lines.Head + "\n")
            secondLine |> should equal (lines[1] + "\n")
            thirdLine |> should equal (lines[2] + "\n")

            blankLine |> should equal (lines[3] + "\n")
        }

    [<Test>]
    member _.testEagerParser() =
        task {
            use cnx = newConnection ()

            let! sentences = Parser.run cnx.Reader (Parser.eager sentenceParser)
            let! blankLine = Parser.run cnx.Reader utf8line

            sentences |> should equal (lines[..2] |> List.map addNewLine)
            blankLine |> should equal (lines[3] + "\n")
        }

    [<Test>]
    member _.testMap() =
        task {
            let! wc = parseWordCount |> Parser.run (newConnection ()).Reader
            wc |> should equal (lines[0] |> wordCount)
        }


    [<Test>]
    member _.testParserFail() : Task =
        let failed = Parser.failed "Fail" |> Parser.map ((+) 1)

        Assert.ThrowsAsync<ParseError>(fun () ->
            task {
                use cnx = newConnection ()
                let! _ = Parser.run cnx.Reader failed
                return ()
            })

    [<Test>]
    member _.testUnfoldEmitsStateAndResult(ct: CancellationToken) =
        task {
            use cnx = newConnection ()

            let! stream = Parser.unfold (takeHeadN 2) |> Parser.run cnx.Reader
            let! results = stream.ToListAsync(ct)

            results |> should equal
            <| [ struct (1, lines[0] + "\n"); struct (2, lines[1] + "\n") ]
        }

    [<Test>]
    member _.testAsyncEnumSelect(ct: CancellationToken) =
        task {
            use cnx = newConnection ()

            let! stream =
                Parser.unfold (takeHeadN 2)
                |> Parser.map _.Select(fun struct (s, r) -> $"%d{s}:%s{r.Trim()}")
                |> Parser.run cnx.Reader

            let! results = stream.ToListAsync(ct)

            results |> should equal [ $"1:%s{lines[0]}"; $"2:%s{lines[1]}" ]
        }
