namespace FryProxy.Tests.Http

open System.Buffers
open System.IO
open System.IO.Pipelines
open System.Text
open FryProxy.Http
open FsUnit
open NUnit.Framework

type FieldTests() =

    static member private encodeToPipeCases =
        let tc name (field: Field) (expected: string) =
            TestCaseData(field).Returns(Encoding.UTF8.GetBytes expected).SetName(name)

        [ tc "empty field value" { Name = "X-Empty"; Value = "" } "X-Empty: \r\n"
          tc "plain field value" { Name = "Content-Length"; Value = "123" } "Content-Length: 123\r\n"
          tc "UTF-8 field value" { Name = "X-Label"; Value = "café" } "X-Label: café\r\n" ]

    [<TestCaseSource(nameof FieldTests.encodeToPipeCases)>]
    member _.testEncodeToPipe(field: Field) =
        let writer = ArrayBufferWriter()
        Field.encodeToPipe field writer
        writer.WrittenSpan.ToArray()

    static member private encodeListToPipeCases =
        let tc name (fields: Field list) (expected: string) =
            TestCaseData(fields).Returns(Encoding.UTF8.GetBytes expected).SetName(name)

        [ tc "empty field list" [] ""
          tc "single field" [ { Name = "Content-Length"; Value = "123" } ] "Content-Length: 123\r\n"

          tc "multiple fields including UTF-8 value"
          <| [ { Name = "Host"; Value = "example.com" }
               { Name = "X-Label"; Value = "café" } ]
          <| "Host: example.com\r\nX-Label: café\r\n" ]

    [<TestCaseSource(nameof FieldTests.encodeListToPipeCases)>]
    member _.testEncodeListToPipe(fields: Field list) =
        let writer = ArrayBufferWriter()
        Field.encodeListToPipe fields writer
        writer.WrittenSpan.ToArray()

    [<Test>]
    member _.testEncodeToPipeDoesNotFlush() =
        task {
            use stream = new MemoryStream()
            let writer = PipeWriter.Create(stream, StreamPipeWriterOptions(leaveOpen = true))

            Field.encodeToPipe { Name = "X-First"; Value = "one" } writer
            stream.Length |> should equal 0L

            Field.encodeListToPipe [ { Name = "X-Second"; Value = "two" } ] writer
            stream.Length |> should equal 0L

            try
                let! _ = writer.FlushAsync()

                Encoding.UTF8.GetString(stream.ToArray())
                |> should equal "X-First: one\r\nX-Second: two\r\n"
            finally
                writer.Complete()
        }

    static member private decodeValueCases =
        let case (line: string) (values: string list) =
            TestCaseData(line, ExpectedResult = values)

        seq {
            yield case "" List.empty
            yield case "," List.empty
            yield case ",  ," List.empty
            yield case "application/json" [ "application/json" ]
            yield case "application/json " [ "application/json" ]
            yield case " application/json" [ "application/json" ]
            yield case "application/json , text/xml" [ "application/json"; "text/xml" ]
            yield case "application/json , , text/xml" [ "application/json"; "text/xml" ]
        }

    [<TestCaseSource(nameof FieldTests.decodeValueCases)>]
    member this.testDecodeValue(value) = Field.splitValues value

    static member private decodeFieldCases =
        let success (line: string) (header: string * string) =
            TestCaseData(line, ExpectedResult = ValueSome header)

        let failure (line: string) =
            TestCaseData(line, ExpectedResult = (ValueNone: (string * string) voption))

        seq {
            yield failure ""
            yield failure ":Hello"
            yield failure "Accept"

            yield success "Accept:" ("Accept", "")
            yield success "Accept: " ("Accept", "")
            yield success "Accept: application/json" ("Accept", "application/json")
            yield success "Accept : application/json" ("Accept", "application/json")
            yield success " Accept : application/json" ("Accept", "application/json")

            yield
                success "Accept: application/json,application/xml"
                <| ("Accept", "application/json,application/xml")

            yield success "Accept: application/json: charset=utf-8" ("Accept", "application/json: charset=utf-8")
            yield success "Accept: café" ("Accept", "café")
            yield success "Accept: application/json\r\n" ("Accept", "application/json")
        }

    [<TestCaseSource(nameof FieldTests.decodeFieldCases)>]
    member this.testSplitNameValue(line: string) =
        Field.trySplitNameValue (ReadOnlySequence(Encoding.UTF8.GetBytes line))

    static member private foldedLineCases =
        let case (line: string) (expected: string voption) =
            TestCaseData(line, ExpectedResult = expected)

        seq {
            yield case "" ValueNone
            yield case "Accept: application/json\r\n" ValueNone
            yield case " application/json\r\n" (ValueSome "application/json")
            yield case "\t application/json \r\n" (ValueSome "application/json")
            yield case " café\r\n" (ValueSome "café")
        }

    [<TestCaseSource(nameof FieldTests.foldedLineCases)>]
    member this.testFoldedLine(line: string) =
        Field.tryFoldedLine (ReadOnlySequence(Encoding.UTF8.GetBytes line))
