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
      <| TypedField.createTyped FieldType.Host (ascii "")
      <| Encoding.UTF8.GetBytes "Host: \r\n"

      tc "plain typed field value"
      <| TypedField.createTyped FieldType.ContentLength (ascii "123")
      <| Encoding.UTF8.GetBytes "Content-Length: 123\r\n"

      tc "UTF-8 generic field value"
      <| TypedField.createGeneric (ascii "X-Label") (utf8 "café")
      <| Encoding.UTF8.GetBytes "X-Label: café\r\n"

      tc "obs-text generic field value"
      <| TypedField.createGeneric (ascii "X-Trace") (ReadOnlyMemory [| 0x80uy |])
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
    let value = ascii "example.test"

    TypedField.createTyped FieldType.Host value |> should equal
    <| { Kind = Typed FieldType.Host
         Name = TypedField.Names[int FieldType.Host]
         Value = value }

[<Test>]
let testCreateGenericUsesGivenNameAndValue () =
    let name = ascii "X-Request-Id"

    let value = ascii "f47ac10b-58cc-4372-a567-0e02b2c3d479"

    TypedField.createGeneric name value |> should equal
    <| { Kind = Generic; Name = name; Value = value }

[<Test>]
let testEqualityComparesNameAndValueBytesAcrossDifferentMemories () =
    let left =
        TypedField.createGeneric (ascii "X-Request-Id") (ascii "f47ac10b-58cc-4372-a567-0e02b2c3d479")

    let right =
        TypedField.createGeneric (ascii "X-Request-Id") (ascii "f47ac10b-58cc-4372-a567-0e02b2c3d479")

    left |> should equal right
    left.Equals(box right) |> shouldEqual true
    left.Equals(box "not a typed field") |> shouldEqual false
    left.GetHashCode() |> should equal (right.GetHashCode())

[<Test>]
let testEqualityIncludesKindNameAndValue () =
    let name = ascii "X-Request-Id"
    let value = ascii "request-123"
    let field = TypedField.createGeneric name value

    field = TypedField.createGeneric (ascii "X-Trace") value |> shouldEqual false
    field = TypedField.createGeneric name (ascii "request-456") |> shouldEqual false
    { field with Kind = Typed FieldType.Host } = field |> shouldEqual false

[<Test>]
let testContentTypeFieldStringProperties () =
    let field = TypedField.createTyped FieldType.ContentType (ascii "application/json")

    field.NameString |> should equal "Content-Type"
    field.ValueString |> should equal "application/json"
    field.ToString() |> should equal "Content-Type: application/json"

let private tryParseIntoSuccessCases =
    let tc (name: string) (line: byte ReadOnlyMemory) (field: TypedField) =
        let expected: Result<TypedField, HttpStatusCode> = Ok field
        TestCaseData(line, field.Name.Length + field.Value.Length).Returns(expected).SetName(name)

    let tokenChars =
        "!#$%&'*+-.^_`|~0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz"

    [ tc "empty field value" (ascii "X:") (TypedField.createGeneric (ascii "X") (ascii ""))
      tc "OWS-only field value" (ascii "X: \t") (TypedField.createGeneric (ascii "X") (ascii ""))
      tc "single-character field name" (ascii "A:v") (TypedField.createGeneric (ascii "A") (ascii "v"))
      tc "obs-text field value" [| 'X'B; ':'B; 0x80uy |] (TypedField.createGeneric (ascii "X") [| 0x80uy |])
      tc "UTF-8 field value" (utf8 "X-Trace: café") (TypedField.createGeneric (ascii "X-Trace") (utf8 "café"))
      tc "generic field" (ascii "X-Trace: sample") (TypedField.createGeneric (ascii "X-Trace") (ascii "sample"))
      tc "generic field with terminal LF" (ascii "X-Trace: sample\n")
      <| (TypedField.createGeneric (ascii "X-Trace") (ascii "sample"))

      tc "typed field with terminal CRLF" (ascii "Host:value\r\n")
      <| (TypedField.createTyped FieldType.Host (ascii "value"))

      tc "field name containing all RFC token characters" (ascii $"{tokenChars}:v")
      <| (TypedField.createGeneric (ascii tokenChars) (ascii "v"))

      tc "field value trims surrounding OWS" (ascii "X-Trace:\tleft right \t")
      <| (TypedField.createGeneric (ascii "X-Trace") (ascii "left right"))

      tc "visible bytes and internal whitespace" (ascii "X: a b\tc")
      <| (TypedField.createGeneric (ascii "X") (ascii "a b\tc"))

      tc "typed Host field with exact destination size" (ascii "Host:value")
      <| (TypedField.createTyped FieldType.Host (ascii "value"))

      tc "case-insensitive typed field name" (ascii "content-type: application/json")
      <| (TypedField.createTyped FieldType.ContentType (ascii "application/json")) ]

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

      tc "generic field destination too small" (ascii "X:a") 1 HttpStatusCode.RequestHeaderFieldsTooLarge
      tc "typed field destination too small" (ascii "Host:value") 8 HttpStatusCode.RequestHeaderFieldsTooLarge ]

[<TestCaseSource(nameof tryParseIntoSuccessCases)>]
[<TestCaseSource(nameof tryParseIntoFailureCases)>]
let testTryParseIntoMatchesExpectedResult (line: byte ReadOnlyMemory) (destinationLength: int) =
    let destination = Memory(Array.zeroCreate destinationLength)
    TypedField.tryParseInto destination (ReadOnlySequence line)

[<Test>]
let testManagedSizeReportsStructAndMemoryDescriptors () =
    Unsafe.SizeOf<TypedField>() |> should lessThanOrEqualTo 40
