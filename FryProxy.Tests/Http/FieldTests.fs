module FryProxy.Tests.Http.FieldTests

open System.Buffers
open System.Text
open FryProxy.Http
open NUnit.Framework

let private encodeToPipeCases =
    let tc name (field: Field) (expected: string) =
        TestCaseData(field).Returns(Encoding.UTF8.GetBytes expected).SetName(name)

    [ tc "empty field value" { Name = "X-Empty"; Value = "" } "X-Empty: \r\n"
      tc "plain field value" { Name = "Content-Length"; Value = "123" } "Content-Length: 123\r\n"
      tc "UTF-8 field value" { Name = "X-Label"; Value = "café" } "X-Label: café\r\n" ]

[<TestCaseSource(nameof encodeToPipeCases)>]
let testEncodeToPipe (field: Field) =
    let writer = ArrayBufferWriter()
    Field.encodeToPipe field writer
    writer.WrittenSpan.ToArray()

let private encodeListToPipeCases =
    let tc name (fields: Field list) (expected: string) =
        TestCaseData(fields).Returns(Encoding.UTF8.GetBytes expected).SetName(name)

    [ tc "empty field list" [] ""
      tc "single field" [ { Name = "Content-Length"; Value = "123" } ] "Content-Length: 123\r\n"

      tc "multiple fields including UTF-8 value"
      <| [ { Name = "Host"; Value = "example.com" }
           { Name = "X-Label"; Value = "café" } ]
      <| "Host: example.com\r\nX-Label: café\r\n" ]

[<TestCaseSource(nameof encodeListToPipeCases)>]
let testEncodeListToPipe (fields: Field list) =
    let writer = ArrayBufferWriter()
    Field.encodeListToPipe fields writer
    writer.WrittenSpan.ToArray()

let private decodeValueCases =
    let case (line: string) (values: string list) =
        TestCaseData(line, ExpectedResult = values)

    [ case "" List.empty
      case "," List.empty
      case ",  ," List.empty
      case "application/json" [ "application/json" ]
      case "application/json " [ "application/json" ]
      case " application/json" [ "application/json" ]
      case "application/json , text/xml" [ "application/json"; "text/xml" ]
      case "application/json , , text/xml" [ "application/json"; "text/xml" ] ]

[<TestCaseSource(nameof decodeValueCases)>]
let testDecodeValue (value: string) = Field.splitValues value

let private decodeFieldCases =
    let success (line: string) (header: string * string) =
        TestCaseData(line, ExpectedResult = ValueSome header)

    let failure (line: string) =
        TestCaseData(line, ExpectedResult = (ValueNone: (string * string) voption))

    [ failure ""
      failure ":Hello"
      failure "Accept"
      failure " Accept: value"
      failure "Accept : value"
      failure "Accept\t: value"
      failure "A B: value"
      failure "café: value"

      success "Accept:" ("Accept", "")
      success "Accept: " ("Accept", "")
      success "Accept:\t \t" ("Accept", "")
      success "Accept: application/json" ("Accept", "application/json")
      success "Accept:\t application/json \t" ("Accept", "application/json")

      success "Accept: application/json,application/xml"
      <| ("Accept", "application/json,application/xml")

      success "Accept: application/json: charset=utf-8" ("Accept", "application/json: charset=utf-8")
      success "accept: value" ("Accept", "value")
      success "cOnTeNt-LeNgTh: 12" ("Content-Length", "12")
      success "x-custom: value" ("x-custom", "value")
      success "Accept: café" ("Accept", "café")
      success "Accept: application/json\r\n" ("Accept", "application/json")
      success "Accept: application/json\n" ("Accept", "application/json")

      failure "X: bad\u0000value"
      failure "X: bad\u007fvalue"
      failure "X: bad\rvalue"
      failure "X: bad\nvalue"
      failure "X: bad\u000bvalue" ]

[<TestCaseSource(nameof decodeFieldCases)>]
let testSplitNameValue (line: string) =
    Field.tryParseNameValue (ReadOnlySequence(Encoding.UTF8.GetBytes line))

let private foldedLineCases =
    let case (line: string) (expected: string voption) =
        TestCaseData(line, ExpectedResult = expected)

    [ case "" ValueNone
      case "Accept: application/json\r\n" ValueNone
      case " application/json\r\n" (ValueSome "application/json")
      case "\t application/json \r\n" (ValueSome "application/json")
      case " café\r\n" (ValueSome "café")
      case " \u0000value" ValueNone
      case " \u007fvalue" ValueNone
      case " value\rmore" ValueNone
      case " value\nmore" ValueNone
      case " \u000bvalue" ValueNone ]

[<TestCaseSource(nameof foldedLineCases)>]
let testFoldedLine (line: string) =
    Field.tryFoldedLine (ReadOnlySequence(Encoding.UTF8.GetBytes line))
