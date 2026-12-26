module FryProxy.Tests.Http.FieldListTests

open System
open System.Buffers
open System.Net
open System.Text
open FryProxy.Http
open FsUnit
open NUnit.Framework

let private ascii (value: string) =
    Encoding.ASCII.GetBytes value |> ReadOnlyMemory

let private sequence (line: string) = ReadOnlySequence(ascii line)

let private ok field : Result<TypedField, HttpStatusCode> = Ok field
let private error status : Result<TypedField, HttpStatusCode> = Error status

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
let ``reports approximate managed object size`` () =
    let warmup = new FieldList()
    (warmup :> IDisposable).Dispose()

    let before = GC.GetAllocatedBytesForCurrentThread()
    let instance = new FieldList()
    let bytes = GC.GetAllocatedBytesForCurrentThread() - before

    TestContext.WriteLine($"FieldList construction allocation, including backing storage: {bytes} bytes")
    bytes |> should be (lessThanOrEqualTo 232L)
    GC.KeepAlive(instance)
