module FryProxy.Tests.Http.FieldListTests

open System
open System.Buffers
open System.Net
open System.Text
open FryProxy.Http
open FryProxy.Lib
open FsUnit
open NUnit.Framework

let private ascii (value: string) =
    Encoding.ASCII.GetBytes value |> ReadOnlyMemory

let private sequence (line: string) = ReadOnlySequence(ascii line)

let private ok field : Result<TypedField, HttpStatusCode> = Ok field
let private error status : Result<TypedField, HttpStatusCode> = Error status

let private withField fieldType value =
    let fields = new FieldList()
    fields.Add(TypedField.createTyped fieldType (ascii value))
    fields

let private encodeToCases =
    let tc (name: string) (fields: TypedField array) (expected: string) =
        TestCaseData(fields).Returns(Encoding.UTF8.GetBytes expected).SetName(name)

    [ tc "empty field list" [||] ""

      tc "single typed field"
      <| [| TypedField.createTyped FieldType.ContentLength (ascii "123") |]
      <| "Content-Length: 123\r\n"

      tc "multiple fields including UTF-8 value"
      <| [| TypedField.createTyped FieldType.Host (ascii "example.com")
            TypedField.createGeneric (ascii "X-Label") (Encoding.UTF8.GetBytes "café" |> ReadOnlyMemory) |]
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
        [| for i in 0..29 -> ok (TypedField.createGeneric (ascii $"X-{i}") (ascii $"value-{i}")) |]

    let parsed = [| for i in 0..29 -> fields.TryParse(sequence $"X-{i}: value-{i}") |]

    parsed |> should equal <| expected

[<Test>]
let ``TryParse propagates parse error and remains usable`` () =
    use fields = new FieldList()

    fields.TryParse(sequence "A B:x") |> should equal
    <| error HttpStatusCode.BadRequest

    fields.TryParse(sequence "X: ok") |> should equal
    <| ok (TypedField.createGeneric (ascii "X") (ascii "ok"))

[<TestCase(FieldType.ContentLength)>]
[<TestCase(FieldType.Connection)>]
[<TestCase(FieldType.Host)>]
[<TestCase(FieldType.Expect)>]
[<TestCase(FieldType.TransferEncoding)>]
[<TestCase(FieldType.ContentType)>]
[<TestCase(FieldType.MaxForwards)>]
let ``TryFind returns the first field with the requested type`` (fieldType: FieldType) =
    use fields = new FieldList()
    fields.Add(TypedField.createGeneric (ascii "X-Test") (ascii "other"))
    fields.Add(TypedField.createTyped fieldType (ascii "first"))
    fields.Add(TypedField.createTyped fieldType (ascii "second"))

    fields.TryFind fieldType |> should equal
    <| ValueSome(TypedField.createTyped fieldType (ascii "first"))

[<Test>]
let ``TryFind returns None when the requested type is absent`` () =
    use fields = withField FieldType.Host "example.org"

    fields.TryFind FieldType.MaxForwards
    |> should equal (ValueNone: TypedField voption)

[<Test>]
let ``ContentLength returns the field`` () =
    use fields = withField FieldType.ContentLength "42"

    fields.ContentLength |> should equal
    <| ValueSome(TypedField.createTyped FieldType.ContentLength (ascii "42"))

[<Test>]
let ``Connection returns the field`` () =
    use fields = withField FieldType.Connection "keep-alive"

    fields.Connection |> should equal
    <| ValueSome(TypedField.createTyped FieldType.Connection (ascii "keep-alive"))

[<Test>]
let ``Host returns the field`` () =
    use fields = withField FieldType.Host "example.org"

    fields.Host |> should equal
    <| ValueSome(TypedField.createTyped FieldType.Host (ascii "example.org"))

[<Test>]
let ``Expect returns the field`` () =
    use fields = withField FieldType.Expect "100-continue"

    fields.Expect |> should equal
    <| ValueSome(TypedField.createTyped FieldType.Expect (ascii "100-continue"))

[<Test>]
let ``TransferEncoding returns the field`` () =
    use fields = withField FieldType.TransferEncoding "chunked"

    fields.TransferEncoding |> should equal
    <| ValueSome(TypedField.createTyped FieldType.TransferEncoding (ascii "chunked"))

[<Test>]
let ``ContentType returns the field`` () =
    use fields = withField FieldType.ContentType "text/plain"

    fields.ContentType |> should equal
    <| ValueSome(TypedField.createTyped FieldType.ContentType (ascii "text/plain"))

[<Test>]
let ``MaxForwards returns the field`` () =
    use fields = withField FieldType.MaxForwards "3"

    fields.MaxForwards |> should equal
    <| ValueSome(TypedField.createTyped FieldType.MaxForwards (ascii "3"))

[<Test>]
let ``Clear does not take ownership of added field memory`` () =
    let field = TypedField.createTyped FieldType.Host (ascii "value")
    use fields = new FieldList()

    fields.Add field
    fields.Clear()

    field.ValueString |> should equal "value"

[<Test>]
let ``Dispose is idempotent and allows reuse`` () =
    use fields = new FieldList()

    fields.TryParse(sequence "X:1") |> should equal
    <| ok (TypedField.createGeneric (ascii "X") (ascii "1"))

    (fields :> IDisposable).Dispose()
    (fields :> IDisposable).Dispose()

    fields.TryParse(sequence "Y:2") |> should equal
    <| ok (TypedField.createGeneric (ascii "Y") (ascii "2"))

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
