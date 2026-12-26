module FryProxy.Tests.Http.TypedFieldTests

#nowarn FS3391

open System
open System.Buffers
open System.Net
open System.Runtime.CompilerServices
open System.Text
open FryProxy.Http
open FsUnit
open FsUnitTyped
open NUnit.Framework

let inline private utf8 (str: string) =
    Encoding.UTF8.GetBytes str |> ReadOnlyMemory

let inline private ascii (str: string) =
    Encoding.ASCII.GetBytes str |> ReadOnlyMemory

let private encodeToCases =
    let tc (name: string) (field: TypedField) (expected: byte array) =
        TestCaseData(field).Returns(expected).SetName(name)

    [ tc "empty typed field value"
      <| TypedField.typed FieldType.Host ""B
      <| Encoding.UTF8.GetBytes "Host: \r\n"

      tc "plain typed field value"
      <| TypedField.typed FieldType.ContentLength "123"B
      <| Encoding.UTF8.GetBytes "Content-Length: 123\r\n"

      tc "UTF-8 generic field value"
      <| TypedField.generic "X-Label"B (utf8 "café")
      <| Encoding.UTF8.GetBytes "X-Label: café\r\n"

      tc "obs-text generic field value"
      <| TypedField.generic "X-Trace"B (ReadOnlyMemory [| 0x80uy |])
      <| [| 'X'B; '-'B; 'T'B; 'r'B; 'a'B; 'c'B; 'e'B; ':'B; ' 'B; 0x80uy; '\r'B; '\n'B |] ]

[<TestCaseSource(nameof encodeToCases)>]
let ``EncodeTo writes an HTTP field line`` (field: TypedField) =
    let writer = ArrayBufferWriter<byte>()
    field.EncodeTo writer
    writer.WrittenSpan.ToArray()

[<Test>]
let testFieldTypesAreContiguousAndNamesStayIndexAligned () =
    let values = Enum.GetValues<FieldType>()

    values |> Array.map int |> should equal [| 0 .. TypedField.Names.Length - 1 |]

    values
    |> Array.map TypedField.typedName
    |> Array.forall (fun name -> name.Length > 0)
    |> shouldEqual true

[<Test>]
let testCreateTypedUsesCanonicalNameAndGivenValue () =
    let value = "example.test"B

    TypedField.typed FieldType.Host value |> should equal
    <| { Kind = Typed FieldType.Host
         Name = TypedField.Names[int FieldType.Host]
         Value = value }

[<Test>]
let testCreateGenericUsesGivenNameAndValue () =
    let name = "X-Request-Id"B

    let value = "f47ac10b-58cc-4372-a567-0e02b2c3d479"B

    TypedField.generic name value |> should equal
    <| { Kind = Generic; Name = name; Value = value }

[<Test>]
let testEqualityComparesNameAndValueBytesAcrossDifferentMemories () =
    let left =
        TypedField.generic "X-Request-Id"B "f47ac10b-58cc-4372-a567-0e02b2c3d479"B

    let right =
        TypedField.generic "X-Request-Id"B "f47ac10b-58cc-4372-a567-0e02b2c3d479"B

    left |> should equal right
    left.Equals(box right) |> shouldEqual true
    left.Equals(box "not a typed field") |> shouldEqual false
    left.GetHashCode() |> should equal (right.GetHashCode())

[<Test>]
let testEqualityIncludesKindNameAndValue () =
    let name = "X-Request-Id"B
    let value = "request-123"B
    let field = TypedField.generic name value

    field = TypedField.generic "X-Trace"B value |> shouldEqual false
    field = TypedField.generic name "request-456"B |> shouldEqual false
    { field with Kind = Typed FieldType.Host } = field |> shouldEqual false

[<Test>]
let testContentTypeFieldStringProperties () =
    let field = TypedField.typed FieldType.ContentType "application/json"B

    field.NameString |> should equal "Content-Type"
    field.ValueString |> should equal "application/json"
    field.ToString() |> should equal "Content-Type: application/json"

let private tryParseIntoSuccessCases =
    let tc (name: string) (line: byte ReadOnlyMemory) (field: TypedField) =
        let expected: Result<TypedField, HttpStatusCode> = Ok field
        TestCaseData(line, field.Name.Length + field.Value.Length).Returns(expected).SetName(name)

    let tokenChars =
        "!#$%&'*+-.^_`|~0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz"

    [ tc "empty field value" "X:"B (TypedField.generic "X"B ""B)
      tc "OWS-only field value" "X: \t"B (TypedField.generic "X"B ""B)
      tc "single-character field name" "A:v"B (TypedField.generic "A"B "v"B)
      tc "obs-text field value" [| 'X'B; ':'B; 0x80uy |] (TypedField.generic "X"B [| 0x80uy |])
      tc "UTF-8 field value" (utf8 "X-Trace: café") (TypedField.generic "X-Trace"B (utf8 "café"))
      tc "generic field" "X-Trace: sample"B (TypedField.generic "X-Trace"B "sample"B)
      
      tc "generic field with terminal LF" "X-Trace: sample\n"B
      <| TypedField.generic "X-Trace"B "sample"B

      tc "typed field with terminal CRLF" "Host:value\r\n"B
      <| TypedField.typed FieldType.Host "value"B

      tc "field name containing all RFC token characters" (ascii $"{tokenChars}:v")
      <| TypedField.generic (ascii tokenChars) "v"B

      tc "field value trims surrounding OWS" "X-Trace:\tleft right \t"B
      <| TypedField.generic "X-Trace"B "left right"B

      tc "visible bytes and internal whitespace" "X: a b\tc"B
      <| TypedField.generic "X"B "a b\tc"B

      tc "typed Host field with exact destination size" "Host:value"B
      <| TypedField.typed FieldType.Host "value"B

      tc "case-insensitive typed field name" "content-type: application/json"B
      <| TypedField.typed FieldType.ContentType "application/json"B ]

let private tryParseIntoFailureCases =
    let tc (name: string) (line: byte ReadOnlyMemory) (destinationLength: int) (status: HttpStatusCode) =
        let expected: Result<TypedField, HttpStatusCode> = Error status
        TestCaseData(line, destinationLength).Returns(expected).SetName(name)

    let badRequest (name: string) (line: string) =
        tc name (utf8 line) 32 HttpStatusCode.BadRequest

    [ badRequest "field without colon" "Host"
      badRequest "field without name" ":value"
      badRequest "leading whitespace before field name" " Accept: value"
      badRequest "whitespace before colon" "Accept : value"
      badRequest "space in field name" "A B: value"
      badRequest "tab in field name" "A\t: value"
      badRequest "non-ASCII field name" "café: value"
      badRequest "NUL in field value" "X: bad\u0000value"
      badRequest "DEL in field value" "X: bad\u007fvalue"
      badRequest "carriage return in field value" "X: bad\rvalue"
      badRequest "line feed in field value" "X: bad\nvalue"

      tc "generic field destination too small" "X:a"B 1 HttpStatusCode.RequestHeaderFieldsTooLarge
      tc "typed field destination too small" "Host:value"B 8 HttpStatusCode.RequestHeaderFieldsTooLarge ]

[<TestCaseSource(nameof tryParseIntoSuccessCases)>]
[<TestCaseSource(nameof tryParseIntoFailureCases)>]
let testTryParseIntoMatchesExpectedResult (line: byte ReadOnlyMemory) (destinationLength: int) =
    let destination = Memory(Array.zeroCreate destinationLength)
    TypedField.tryParseInto destination (ReadOnlySequence line)

let private tryParseFoldedValueIntoCases =
    let tc
        (name: string)
        (line: byte ReadOnlyMemory)
        (destinationLength: int)
        (expected: Result<int, HttpStatusCode>)
        (expectedBytes: byte array)
        =
        TestCaseData(line, destinationLength).Returns(struct (expected, expectedBytes)).SetName(name)

    let badRequest = Error HttpStatusCode.BadRequest
    let tooLarge = Error HttpStatusCode.RequestHeaderFieldsTooLarge

    [ tc "space-prefixed continuation without line break" " value"B 6 (Ok 6) " value"B
      tc "continuation strips terminal CRLF" " value\r\n"B 6 (Ok 6) " value"B
      tc "tab-prefixed continuation strips terminal LF" "\tvalue\n"B 6 (Ok 6) "\tvalue"B
      tc "obs-text is allowed in continuation" [| ' 'B; 0x80uy |] 2 (Ok 2) [| ' 'B; 0x80uy |]
      tc "empty input is not a continuation" ""B 0 (Ok 0) [||]
      tc "non-folded input is not a continuation" "X: value"B 0 (Ok 0) [||]
      tc "NUL is rejected in continuation" " \u0000value"B 8 badRequest (Array.zeroCreate 8)
      tc "DEL is rejected in continuation" " \u007fvalue"B 8 badRequest (Array.zeroCreate 8)
      tc "interior carriage return is rejected" " value\rmore"B 11 badRequest (Array.zeroCreate 11)
      tc "interior line feed is rejected" " value\nmore"B 11 badRequest (Array.zeroCreate 11)
      tc "vertical tab is rejected in continuation" " \u000bvalue"B 8 badRequest (Array.zeroCreate 8)
      tc "folded value destination too small" " value\r\n"B 5 tooLarge (Array.zeroCreate 5) ]

[<TestCaseSource(nameof tryParseFoldedValueIntoCases)>]
let testTryParseFoldedValueIntoValidatesAndCopiesValue (line: byte ReadOnlyMemory) (destinationLength: int) =
    let destination = Memory(Array.zeroCreate destinationLength)
    let result = TypedField.tryParseFoldedValueInto destination (ReadOnlySequence line)
    struct (result, destination.ToArray())

[<Test>]
let testManagedSizeReportsStructAndMemoryDescriptors () =
    Unsafe.SizeOf<TypedField>() |> should lessThanOrEqualTo 40
