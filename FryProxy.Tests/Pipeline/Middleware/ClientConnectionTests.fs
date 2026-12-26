module FryProxy.Tests.Pipeline.Middleware.ConnectionTests

open System.Net.Http
open System.Threading.Tasks
open FryProxy.Http
open FryProxy.Http.Fields
open FryProxy.Pipeline

open FsUnit
open NUnit.Framework

[<Struct>]
type CaptureCtx =
    val Keep: bool
    val Request: RequestMessage voption

    new(req, keep) = { Request = req; Keep = keep }

    new(req) = { Request = ValueOption.Some req; Keep = true }

    interface IClientConnectionAware<CaptureCtx> with
        member this.KeepClientConnection = this.Keep
        member this.WithKeepClientConnection keep = CaptureCtx(this.Request, keep)


let request: RequestMessage =
    { RequestHead =
        { RequestLine = RequestLine.create11 HttpMethod.Get "http://example.org/"
          Fields = [] }
      Body = MessageBody.Empty }

let response = 200us |> Response.empty

let capture req =
    (response, CaptureCtx(req)) |> ValueTask.FromResult

let closeConnectionCases =
    [ TestCaseData({ request with RequestHead.Fields = [ Connection.CloseField ] }, [ Connection.CloseField ])
      TestCaseData({ request with RequestHead.RequestLine.Version = HTTP10 }, List.empty<Field>)
      TestCaseData(
          { request with
              RequestHead =
                  { request.RequestHead with
                      Fields = [ Connection.CloseField ]
                      RequestMessageHead.RequestLine.Version = HTTP10 } },
          List.empty<Field>
      ) ]

[<TestCaseSource(nameof closeConnectionCases)>]
let ``should close connection`` req respFields =
    task {
        let! resp, ctx = Middleware.clientConnection req capture

        ctx.Keep |> should equal false
        ctx.Request.Value |> should equal { req with RequestHead.Fields = [] }

        resp
        |> should
            equal
            { response with
                ResponseHead =
                    { response.ResponseHead with
                        Fields = respFields
                        ResponseMessageHead.StatusLine.Version = req.RequestHead.RequestLine.Version } }
    }

let keepConnectionCases =
    [ TestCaseData(request, List.empty<Field>)
      TestCaseData({ request with RequestHead.Fields = [ Connection.KeepAliveField ] }, List.empty<Field>)
      TestCaseData(
          { request with
              RequestHead =
                  { request.RequestHead with
                      RequestMessageHead.RequestLine.Version = HTTP10
                      Fields = [ Connection.KeepAliveField ] } },
          [ Connection.KeepAliveField ]
      ) ]

[<TestCaseSource(nameof keepConnectionCases)>]
let ``should keep connection`` req respFields =
    task {
        let! resp, ctx = Middleware.clientConnection req capture

        ctx.Keep |> should equal true
        ctx.Request.Value |> should equal { req with RequestHead.Fields = [] }

        resp |> should equal
        <| { response with
               ResponseHead =
                   { response.ResponseHead with
                       Fields = respFields
                       ResponseMessageHead.StatusLine.Version = req.RequestHead.RequestLine.Version } }
    }
