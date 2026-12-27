module FryProxy.Tests.Http.ParseFieldTests

open System.IO
open System.Text
open FryProxy.Http
open FryProxy.IO
open FryProxy.IO.BufferedParser
open FsUnit
open NUnit.Framework

#nowarn FS3391

let private fieldListCases =
    let fieldLines (lines: string list) =
        match lines with
        | [] -> ""
        | _ -> String.concat "\r\n" lines + "\r\n"

    let tc (name: string) (lines: string list) (expected: TypedField list) =
        TestCaseData(fieldLines lines, expected).SetName(name)

    [ tc "empty field list" [] []

      tc "multiple fields preserve order"
      <| [ "Host: example.org"; "Content-Length: 42"; "X-Trace: request" ]
      <| [ TypedField.typed FieldType.Host "example.org"B
           TypedField.typed FieldType.ContentLength "42"B
           TypedField.generic "X-Trace"B "request"B ]

      tc "field names are case-insensitive and duplicate fields are retained"
      <| [ "hOsT: first.example"; "HOST: second.example" ]
      <| [ TypedField.typed FieldType.Host "first.example"B
           TypedField.typed FieldType.Host "second.example"B ]

      tc "empty field values are retained with other fields"
      <| [ "X-Empty:"; "Content-Length: 0" ]
      <| [ TypedField.generic "X-Empty"B ""B
           TypedField.typed FieldType.ContentLength "0"B ]

      tc "field list folds continuation and retains following field"
      <| [ "X-Trace: first"; " second"; "X-Next: next" ]
      <| [ TypedField.generic "X-Trace"B "first second"B
           TypedField.generic "X-Next"B "next"B ]

      tc "typed field folds tab continuation and retains following field"
      <| [ "Content-Type: text/plain"; "\tcharset=utf-8"; "X-Next: next" ]
      <| [ TypedField.typed FieldType.ContentType "text/plain\tcharset=utf-8"B
           TypedField.generic "X-Next"B "next"B ] ]

[<TestCaseSource(nameof fieldListCases)>]
let ``fieldList parses all fields`` (input: string) (expected: TypedField list) =
    task {
        use connection =
            StreamPipe.Borrow(new MemoryStream(Encoding.ASCII.GetBytes input, false))

        use fields = new FieldList()

        do! Parser.run connection.Reader (Parse.fieldList fields)

        fields.ToList() |> should equal expected
    }
