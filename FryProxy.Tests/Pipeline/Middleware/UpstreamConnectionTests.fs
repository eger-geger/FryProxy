module FryProxy.Tests.Pipeline.Middleware.UpstreamConnectionTests

open System.Net.Http
open System.Threading.Tasks
open FryProxy.Http
open FryProxy.Http.Fields
open FryProxy.Pipeline

open FsUnit
open NUnit.Framework

[<Struct>]
type ConCtx =
    val KeepAlive: bool

    new(keepAlive) = { KeepAlive = keepAlive }

    interface ConCtx IUpstreamConnectionAware with
        member this.KeepUpstreamConnection = this.KeepAlive
        member this.WithKeepUpstreamConnection value = ConCtx(value)


let request: RequestMessage =
    { RequestHead =
        { RequestLine = RequestLine.create11 HttpMethod.Get "http://example.org/"
          Fields = [] }
      Body = MessageBody.Empty }

let responder ver fields _ =
    let empty = Response.empty 200us

    { empty with
        ResponseHead =
            { empty.ResponseHead with
                ResponseMessageHead.StatusLine.Version = ver
                Fields = fields } }
    |> ValueTask.FromResult


let testCases =
    let empty = List.empty<Field>

    [ TestCaseData(HTTP10, empty).Returns(false)
      TestCaseData(HTTP11, empty).Returns(true)

      TestCaseData(HTTP10, [ Connection.CloseField ]).Returns(false)
      TestCaseData(HTTP11, [ Connection.CloseField ]).Returns(false)

      TestCaseData(HTTP10, [ Connection.KeepAliveField ]).Returns(true)
      TestCaseData(HTTP11, [ Connection.KeepAliveField ]).Returns(true) ]

[<TestCaseSource(nameof testCases)>]
let ``should detect keepAlive and drop connection field`` ver fields =
    let handler: ConCtx RequestHandler = RequestHandler.withContext(responder ver fields)

    task {
        let! resp, ctx = Middleware.upstreamConnection request handler

        resp.ResponseHead.Fields |> should be Empty

        return ctx.KeepAlive
    }
