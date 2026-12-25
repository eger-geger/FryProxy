module FryProxy.Tests.Http.TypedFieldTests

#nowarn FS3391

open System
open System.Buffers
open System.Runtime.CompilerServices
open System.Text
open FryProxy.Http.TypedField
open FsUnit
open FsUnitTyped
open NUnit.Framework

let inline private utf8 (str: string) =
    Encoding.UTF8.GetBytes str |> ReadOnlyMemory

let inline private ascii (str: string) =
    Encoding.ASCII.GetBytes str |> ReadOnlyMemory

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
    let tc (name: string) (line: byte ReadOnlyMemory) (expected: TypedField) =
        TestCaseData(line, expected.Name.Length + expected.Value.Length).Returns(ValueSome expected).SetName(name)

    let tokenChars =
        "!#$%&'*+-.^_`|~0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz"

    [ tc "empty field value" (ascii "X:") (TypedField.createGeneric (ascii "X") (ascii ""))
      tc "OWS-only field value" (ascii "X: \t") (TypedField.createGeneric (ascii "X") (ascii ""))
      tc "single-character field name" (ascii "A:v") (TypedField.createGeneric (ascii "A") (ascii "v"))
      tc "obs-text field value" [| 'X'B; ':'B; 0x80uy |] (TypedField.createGeneric (ascii "X") [| 0x80uy |])
      tc "UTF-8 field value" (utf8 "X-Trace: café") (TypedField.createGeneric (ascii "X-Trace") (utf8 "café"))
      tc "generic field" (ascii "X-Trace: sample") (TypedField.createGeneric (ascii "X-Trace") (ascii "sample"))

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
    let tc (name: string) (line: string) =
        TestCaseData(utf8 line, 32).Returns(ValueNone: TypedField ValueOption).SetName(name)

    [ tc "field without colon" "Host"
      tc "field without name" ":value"
      tc "leading whitespace before field name" " Accept: value"
      tc "whitespace before colon" "Accept : value"
      tc "space in field name" "A B: value"
      tc "tab in field name" "A\t: value"
      tc "non-ASCII field name" "café: value"
      tc "NUL in field value" "X: bad\u0000value"
      tc "DEL in field value" "X: bad\u007fvalue"
      tc "carriage return in field value" "X: bad\rvalue"
      tc "line feed in field value" "X: bad\nvalue" ]

[<TestCaseSource(nameof tryParseIntoSuccessCases)>]
[<TestCaseSource(nameof tryParseIntoFailureCases)>]
let testTryParseIntoMatchesExpectedValue (line: byte ReadOnlyMemory) (destinationLength: int) =
    let destination = Memory(Array.zeroCreate destinationLength)
    TypedField.tryParseInto destination (ReadOnlySequence line)

[<TestCase("X:a", 1, TestName = "generic field destination too small")>]
[<TestCase("Host:value", 8, TestName = "typed field destination too small")>]
let testTryParseIntoThrowsWhenDestinationIsTooSmall (line: string) (destinationLength: int) =
    let destination = Memory(Array.zeroCreate destinationLength)

    (fun () -> ignore <| TypedField.tryParseInto destination (ReadOnlySequence(utf8 line)))
    |> should throw typeof<ArgumentException>

[<Test>]
let testManagedSizeReportsStructAndMemoryDescriptors () =
    Unsafe.SizeOf<TypedField>() |> should lessThanOrEqualTo 40
