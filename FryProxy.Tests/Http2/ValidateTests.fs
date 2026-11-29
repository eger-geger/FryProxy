module FryProxy.Tests.Http2.ValidateTests

open FryProxy.Http
open FryProxy.Http2
open NUnit.Framework

let trailerFieldsCases () =
    let tc (name: string) (fields: Field list) (expected: Result<Field list, string>) =
        TestCaseData(fields).Returns(expected).SetName(name)

    let valid name fields = tc name fields (Ok fields)
    let invalid name fields error = tc name fields (Error error)

    [ valid "accepts valid trailer fields" [ { Name = "grpc-status"; Value = "0" } ]

      invalid "rejects pseudo-header fields in trailers"
      <| [ { Name = ":status"; Value = "200" } ]
      <| "Field names must be lowercase and use token characters."

      invalid "rejects TE even when its value is trailers"
      <| [ { Name = "te"; Value = "trailers" } ]
      <| "Trailer sections must not contain TE fields."

      invalid "rejects invalid field names in trailers" [ { Name = "X-Test"; Value = "value" } ]
      <| "Field names must be lowercase and use token characters."

      invalid "rejects invalid field values in trailers" [ { Name = "x-test"; Value = null } ]
      <| "Field values contain invalid characters."

      invalid "rejects connection-specific fields in trailers"
      <| [ { Name = "connection"; Value = "close" } ]
      <| "Messages must not contain connection-specific fields." ]

[<TestCaseSource(nameof trailerFieldsCases)>]
let testTrailerFields (fields: Field list) = Validate.trailerFields fields

let tokenCases () =
    let tc (name: string) (value: string) (expected: bool) =
        TestCaseData(value).Returns(expected).SetName(name)

    let positive name value = tc name value true
    let negative name value = tc name value false

    [ positive "accepts lowercase token characters across the allowed ranges"
      <| "!#$%&'*+-.^_`|~0123456789abcdefghijklmnopqrstuvwxyz"
      negative "rejects an invalid token character" "m:thod"
      negative "rejects uppercase token characters" "Method"
      negative "rejects whitespace" "method name"
      negative "rejects a null token string" null
      negative "rejects an empty token string" "" ]

[<TestCaseSource(nameof tokenCases)>]
let testIsToken (value: string) = Validate.isToken value
