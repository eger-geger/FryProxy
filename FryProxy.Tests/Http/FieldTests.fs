namespace FryProxy.Tests.Http

open System
open System.Buffers
open System.Text
open FryProxy.Http
open NUnit.Framework

type FieldTests() =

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
        let success (line: string) header =
            TestCaseData(line, ExpectedResult = Some header)

        let failure (line: string) =
            TestCaseData(line, ExpectedResult = None)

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
        let case (line: string) expected =
            TestCaseData(line, ExpectedResult = expected)

        seq {
            yield case "" None
            yield case "Accept: application/json\r\n" None
            yield case " application/json\r\n" (Some "application/json")
            yield case "\t application/json \r\n" (Some "application/json")
            yield case " café\r\n" (Some "café")
        }

    [<TestCaseSource(nameof FieldTests.foldedLineCases)>]
    member this.testFoldedLine(line: string) =
        Field.tryFoldedLine (ReadOnlySequence(Encoding.UTF8.GetBytes line))
