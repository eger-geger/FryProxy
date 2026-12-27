module FryProxy.Tests.Pipeline.Middleware.MaxForwardsTests

open System.Net
open System.Net.Http
open System.Text
open System.Threading.Tasks
open FryProxy.Http
open FryProxy.Http.Fields
open FryProxy.IO
open FryProxy.Pipeline

open FsUnit
open NUnit.Framework

let reqBody =
    MemoryByteSource(Encoding.ASCII.GetBytes "How far can we you push humankind?")

let traceRequest: RequestMessage =
    { RequestHead =
        { RequestLine = { Version = HTTP11; Method = HttpMethod.Trace; Target = "http://proxy.org/" }
          Fields =
            [ FieldOf { MaxForwards = 1u }
              FieldOf(ContentType.TextPlain(Encoding.ASCII))
              FieldOf { ContentLength = uint64 reqBody.Memory.Length } ] }
      Body = MessageBody.Sized reqBody }

let defaultResponse = Response.emptyStatus HttpStatusCode.OK

let echoHandler (req: RequestMessage) =
    (defaultResponse, ValueSome(req)) |> ValueTask.FromResult


[<Test>]
let ``invokes next handler with updated value`` () =
    task {
        let! resp, ctx = Middleware.maxForwards traceRequest echoHandler

        resp |> should equal defaultResponse

        ctx
        |> should equal (traceRequest |> Request.withFieldOf { MaxForwards = 0u } |> ValueSome)
    }

[<Test>]
let ``produces response when value is zero`` () =
    let req = traceRequest |> Request.withFieldOf { MaxForwards = 0u }

    task {
        let! resp, ctx = Middleware.maxForwards req echoHandler

        resp |> should equal (Response.trace req)
        ctx.IsNone |> should be True
    }

let notApplicableCases =
    [ traceRequest |> Request.withoutField NameOf<MaxForwards>
      { traceRequest with
          RequestHead.RequestLine.Method = HttpMethod.Get } ]

[<TestCaseSource(nameof notApplicableCases)>]
let ``delegates to next handler`` req =
    task {
        let! resp, ctx = Middleware.maxForwards req echoHandler

        resp |> should equal defaultResponse
        ctx |> should equal (req |> ValueSome)
    }
