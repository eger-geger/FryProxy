module FryProxy.Tests.Http.FieldListTests

open System
open System.Buffers
open System.Net
open System.Text
open FryProxy.Http
open FryProxy.Lib
open FsUnit
open NUnit.Framework

#nowarn FS3391

let private ascii (value: string) =
    Encoding.ASCII.GetBytes value |> ReadOnlyMemory

let private sequence (line: string) =
    ReadOnlySequence(Encoding.ASCII.GetBytes line |> ReadOnlyMemory)

let private ok field : Result<TypedField, HttpStatusCode> = Ok field
let private error status : Result<TypedField, HttpStatusCode> = Error status

let private withField fieldType (value: byte ReadOnlyMemory) =
    let fields = new FieldList()
    fields.Add(TypedField.typed fieldType value)
    fields

let private encodeToCases =
    let tc (name: string) (fields: TypedField array) (expected: string) =
        TestCaseData(fields).Returns(Encoding.UTF8.GetBytes expected).SetName(name)

    [ tc "empty field list" [||] ""

      tc "single typed field"
      <| [| TypedField.typed FieldType.ContentLength "123"B |]
      <| "Content-Length: 123\r\n"

      tc "multiple fields including UTF-8 value"
      <| [| TypedField.typed FieldType.Host "example.com"B
            TypedField.generic "X-Label"B (Encoding.UTF8.GetBytes "café" |> ReadOnlyMemory) |]
      <| "Host: example.com\r\nX-Label: café\r\n" ]

[<TestCaseSource(nameof encodeToCases)>]
let ``EncodeTo writes all field lines`` (values: TypedField array) =
    use fields = FieldList.OfSeq values

    let writer = ArrayBufferWriter<byte>()
    fields.EncodeTo writer
    writer.WrittenSpan.ToArray()

[<Test>]
let ``TryParse keeps returned fields valid across storage growth`` () =
    use fields = new FieldList()

    let expected =
        [| for i in 0..29 -> ok (TypedField.generic (ascii $"X-{i}") (ascii $"value-{i}")) |]

    let parsed = [| for i in 0..29 -> fields.TryParse(sequence $"X-{i}: value-{i}") |]

    parsed |> should equal <| expected

[<Test>]
let ``TryParse propagates parse error and remains usable`` () =
    use fields = new FieldList()

    fields.TryParse(sequence "A B:x") |> should equal
    <| error HttpStatusCode.BadRequest

    fields.TryParse(sequence "X: ok") |> should equal
    <| ok (TypedField.generic "X"B "ok"B)

let private tryParseFoldedValueCases =
    let tc
        (name: string)
        (fields: TypedField array)
        (line: byte ReadOnlyMemory)
        (expectedResult: Result<bool, HttpStatusCode>)
        (expectedEncoded: string)
        =
        TestCaseData(fields, line).Returns(struct (expectedResult, expectedEncoded)).SetName(name)

    [ tc "appends continuation to only the last field"
      <| [| TypedField.generic "X-First"B "one"B; TypedField.generic "X-Last"B "two"B |]
      <| " three\r\n"B
      <| Ok true
      <| "X-First: one\r\nX-Last: two three\r\n"

      tc "preserves the type and name of the last field"
      <| [| TypedField.typed FieldType.Host "example.test"B |]
      <| "\tport\n"B
      <| Ok true
      <| "Host: example.test\tport\r\n"

      tc "non-folded line is not appended"
      <| [| TypedField.generic "X-Name"B "value"B |]
      <| "Y-Name: other\r\n"B
      <| Ok false
      <| "X-Name: value\r\n"

      tc "invalid folded value leaves the field unchanged"
      <| [| TypedField.generic "X-Name"B "value"B |]
      <| " bad\u0000value"B
      <| Error HttpStatusCode.BadRequest
      <| "X-Name: value\r\n" ]

[<TestCaseSource(nameof tryParseFoldedValueCases)>]
let ``TryParseFoldedValue appends a valid continuation to the last field``
    (initialFields: TypedField array)
    (line: byte ReadOnlyMemory)
    =
    use fields = FieldList.OfSeq initialFields
    let result = fields.TryParseFoldedValue(ReadOnlySequence line)
    let writer = ArrayBufferWriter<byte>()
    fields.EncodeTo writer
    struct (result, Encoding.UTF8.GetString(writer.WrittenSpan))

[<Test>]
let ``TryParseFoldedValue requires a previous field`` () =
    use fields = new FieldList()

    (fun () -> fields.TryParseFoldedValue(sequence " continuation") |> ignore)
    |> should throw typeof<InvalidOperationException>

[<TestCase(FieldType.ContentLength)>]
[<TestCase(FieldType.Connection)>]
[<TestCase(FieldType.Host)>]
[<TestCase(FieldType.Expect)>]
[<TestCase(FieldType.TransferEncoding)>]
[<TestCase(FieldType.ContentType)>]
[<TestCase(FieldType.MaxForwards)>]
let ``TryFind returns the first field with the requested type`` (fieldType: FieldType) =
    use fields = new FieldList()
    fields.Add(TypedField.generic "X-Test"B "other"B)
    fields.Add(TypedField.typed fieldType "first"B)
    fields.Add(TypedField.typed fieldType "second"B)

    fields.TryFind fieldType |> should equal
    <| ValueSome(TypedField.typed fieldType "first"B)

[<Test>]
let ``TryFind returns None when the requested type is absent`` () =
    use fields = withField FieldType.Host "example.org"B

    fields.TryFind FieldType.MaxForwards
    |> should equal (ValueNone: TypedField voption)

[<Test>]
let ``ContentLength returns the field`` () =
    use fields = withField FieldType.ContentLength "42"B

    fields.ContentLength |> should equal
    <| ValueSome(TypedField.typed FieldType.ContentLength "42"B)

[<Test>]
let ``Connection returns the field`` () =
    use fields = withField FieldType.Connection "keep-alive"B

    fields.Connection |> should equal
    <| ValueSome(TypedField.typed FieldType.Connection "keep-alive"B)

[<Test>]
let ``Host returns the field`` () =
    use fields = withField FieldType.Host "example.org"B

    fields.Host |> should equal
    <| ValueSome(TypedField.typed FieldType.Host "example.org"B)

[<Test>]
let ``Expect returns the field`` () =
    use fields = withField FieldType.Expect "100-continue"B

    fields.Expect |> should equal
    <| ValueSome(TypedField.typed FieldType.Expect "100-continue"B)

[<Test>]
let ``TransferEncoding returns the field`` () =
    use fields = withField FieldType.TransferEncoding "chunked"B

    fields.TransferEncoding |> should equal
    <| ValueSome(TypedField.typed FieldType.TransferEncoding "chunked"B)

[<Test>]
let ``ContentType returns the field`` () =
    use fields = withField FieldType.ContentType "text/plain"B

    fields.ContentType |> should equal
    <| ValueSome(TypedField.typed FieldType.ContentType "text/plain"B)

[<Test>]
let ``MaxForwards returns the field`` () =
    use fields = withField FieldType.MaxForwards "3"B

    fields.MaxForwards |> should equal
    <| ValueSome(TypedField.typed FieldType.MaxForwards "3"B)

[<Test>]
let ``Clear does not take ownership of added field memory`` () =
    let field = TypedField.typed FieldType.Host "value"B
    use fields = new FieldList()

    fields.Add field
    fields.Clear()

    field.ValueString |> should equal "value"

[<Test>]
let ``Dispose is idempotent and allows reuse`` () =
    use fields = new FieldList()

    fields.TryParse(sequence "X:1") |> should equal
    <| ok (TypedField.generic "X"B "1"B)

    (fields :> IDisposable).Dispose()
    (fields :> IDisposable).Dispose()

    fields.TryParse(sequence "Y:2") |> should equal
    <| ok (TypedField.generic "Y"B "2"B)

[<Test>]
let ``reports FieldList construction allocation`` () =
    let poolFactory = PoolFactory.Default()

    use warmup = new FieldList()
    do warmup.Clear()

    let before = GC.GetAllocatedBytesForCurrentThread()
    let instance = new FieldList(poolFactory)
    let bytes = GC.GetAllocatedBytesForCurrentThread() - before

    TestContext.WriteLine($"FieldList construction allocation, including backing storage: {bytes} bytes")
    bytes |> should be (lessThanOrEqualTo 72L)
    GC.KeepAlive(instance)
