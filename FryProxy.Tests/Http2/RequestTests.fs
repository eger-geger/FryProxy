module FryProxy.Tests.Http2.RequestTests

open System.Net.Http
open FryProxy.Http
open FryProxy.Http2.Request
open NUnit.Framework

type private RequestResult = Result<struct (HeaderFields * Field list), string>

let private standardRequestFields =
    [ Field.create ":method" "GET"
      Field.create ":scheme" "https"
      Field.create ":authority" "example.com"
      Field.create ":path" "/" ]

let private success httpMethod scheme authority path fields : RequestResult =
    Ok({ Method = httpMethod; Scheme = scheme; Authority = authority; Path = path }, fields)

let private failure message : RequestResult = Error message

let private testCase (name: string) (fields: Field list) (expected: RequestResult) =
    TestCaseData(fields, ExpectedResult = expected, TestName = name)

let requestPathValidationCases =
    let makeFields (httpMethod: HttpMethod) (scheme: string) (path: string voption) =
        [ Field.create ":method" httpMethod.Method
          Field.create ":authority" "example.com"

          if httpMethod <> HttpMethod.Connect then
              Field.create ":scheme" scheme

          if path.IsValueSome then
              Field.create ":path" path.Value ]

    let tc (name: string) (httpMethod: HttpMethod) (scheme: string) (path: string voption) (expected: RequestResult) =
        testCase name (makeFields httpMethod scheme path) expected

    [ tc "accepts an absolute path and query" HttpMethod.Get "https" (ValueSome "/items?id=42")
      <| success HttpMethod.Get "https" "example.com" "/items?id=42" []

      tc "accepts asterisk-form OPTIONS" HttpMethod.Options "http" (ValueSome "*")
      <| success HttpMethod.Options "http" "example.com" "*" []

      tc "rejects asterisk-form path for non-OPTIONS" HttpMethod.Get "http" (ValueSome "*")
      <| failure ":path value '*' is allowed for OPTIONS method only"

      tc "accepts empty path for pathless OPTIONS URI" HttpMethod.Options "https" (ValueSome "")
      <| success HttpMethod.Options "https" "example.com" "" []

      tc "rejects empty path for non-OPTIONS HTTP URI" HttpMethod.Get "http" (ValueSome "")
      <| failure ":path cannot be empty"

      tc "allows empty path for non-HTTP scheme" HttpMethod.Get "mailto" (ValueSome "")
      <| success HttpMethod.Get "mailto" "example.com" "" []

      tc "rejects missing path" HttpMethod.Get "https" ValueNone
      <| failure ":path is required"

      tc "accepts omitted scheme and path for CONNECT" HttpMethod.Connect "" ValueNone
      <| success HttpMethod.Connect "" "example.com" "" []

      tc "rejects a path on CONNECT" HttpMethod.Connect "" (ValueSome "/")
      <| failure "CONNECT requests must omit :scheme and :path"

      tc "rejects a relative path" HttpMethod.Get "https" (ValueSome "items/42")
      <| failure "Invalid :path pseudo-header field"

      tc "rejects malformed percent encoding" HttpMethod.Get "https" (ValueSome "/items%2")
      <| failure "Invalid :path pseudo-header field"

      tc "rejects a URI fragment" HttpMethod.Get "https" (ValueSome "/items#details")
      <| failure "Invalid :path pseudo-header field" ]

let validRequestHeaderCases =
    let tc (name: string) (headers: Field list) =
        testCase name (standardRequestFields @ headers) (success HttpMethod.Get "https" "example.com" "/" headers)

    [ tc "accepts valid fields and preserves duplicates"
      <| [ Field.create "x-test" "value"; Field.create "x-test" "other" ]

      tc "accepts empty field values" [ Field.create "x-test" "" ]

      tc "accepts internal whitespace and obs-text"
      <| [ Field.create "x-test" "\u0021\u007E \t\u0080\u00FF" ]

      tc "accepts TE trailers case-insensitively" [ Field.create "te" "TrAiLeRs" ] ]

let invalidRequestHeaderNameCases =
    let invalidName name fieldName =
        testCase name (standardRequestFields @ [ Field.create fieldName "value" ])
        <| failure "Field names must be lowercase and use token characters."

    [ invalidName "rejects uppercase field names" "X-Test"
      invalidName "rejects null field names" null
      invalidName "rejects empty field names" ""
      invalidName "rejects non-token field-name characters" "x/test"
      invalidName "rejects response pseudo-header fields" ":status" ]

let invalidRequestHeaderValueCases =
    let invalidValue name fieldValue =
        testCase name (standardRequestFields @ [ Field.create "x-test" fieldValue ])
        <| failure "Field values contain invalid characters."

    [ invalidValue "rejects null field values" null
      invalidValue "rejects control characters in field values" "\u0001"
      invalidValue "rejects DEL in field values" "\u007F"
      invalidValue "rejects characters beyond obs-text" "\u0100"
      invalidValue "rejects leading whitespace in field values" " value"
      invalidValue "rejects trailing whitespace in field values" "value\t" ]

let requestHeaderConstraintCases =
    let tc name fields message =
        testCase name (standardRequestFields @ fields) (failure message)

    let connectionField fieldName =
        tc $"rejects connection-specific field %s{fieldName}" [ Field.create fieldName "value" ]
        <| "Messages must not contain connection-specific fields."

    [ tc "rejects invalid TE values" [ Field.create "te" "gzip" ] "TE field value must be trailers."

      tc "returns the first error in field order"
      <| [ Field.create "te" "gzip"; Field.create "X-Test" "value" ]
      <| "TE field value must be trailers."

      tc "checks field names before field values" [ Field.create "X-Test" null ]
      <| "Field names must be lowercase and use token characters."

      tc "checks field values before connection-specific names" [ Field.create "connection" null ]
      <| "Field values contain invalid characters."

      connectionField "connection"
      connectionField "keep-alive"
      connectionField "proxy-connection"
      connectionField "transfer-encoding"
      connectionField "upgrade" ]

let pseudoHeaderValidationCases =
    let tc (name: string) (fields: Field list) (message: string) = testCase name fields (failure message)

    let duplicatePseudoHeader name duplicate =
        tc name (standardRequestFields @ [ duplicate ])
        <| $"Duplicate %s{duplicate.Name} pseudo-header field"

    [ duplicatePseudoHeader "rejects duplicate :method" (Field.create ":method" "GET")
      duplicatePseudoHeader "rejects duplicate :scheme" (Field.create ":scheme" "https")
      duplicatePseudoHeader "rejects duplicate :authority" (Field.create ":authority" "example.com")
      duplicatePseudoHeader "rejects duplicate :path" (Field.create ":path" "/other")

      tc "rejects CONNECT with a scheme"
      <| [ Field.create ":method" "CONNECT"
           Field.create ":scheme" "https"
           Field.create ":authority" "example.com" ]
      <| "CONNECT requests must omit :scheme and :path"

      tc "rejects missing required pseudo-header fields"
      <| [ Field.create ":scheme" "https"
           Field.create ":authority" "example.com"
           Field.create ":path" "/" ]
      <| "Required pseudo-header fields missing: :method" ]

[<TestCaseSource(nameof requestPathValidationCases)>]
[<TestCaseSource(nameof validRequestHeaderCases)>]
[<TestCaseSource(nameof invalidRequestHeaderNameCases)>]
[<TestCaseSource(nameof invalidRequestHeaderValueCases)>]
[<TestCaseSource(nameof requestHeaderConstraintCases)>]
[<TestCaseSource(nameof pseudoHeaderValidationCases)>]
let testRequestHeaderFields fields = requestHeaderFields fields
