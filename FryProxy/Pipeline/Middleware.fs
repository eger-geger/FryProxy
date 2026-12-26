[<RequireQualifiedAccess>]
module FryProxy.Pipeline.Middleware

open System.IO
open System.Net
open System.Net.Http
open System.Threading.Tasks
open FryProxy.Http
open FryProxy.Http.Fields
open FryProxy.Pipeline.RequestHandler

/// Conditionally apply one of the two handlers.
let inline whenMatch condition (a: _ RequestHandler) req (b: _ RequestHandler) =
    if condition req then a.Invoke req else b.Invoke req

/// Resolve a request target for another handler or respond with a bad request.
let resolveTarget (next: Target * RequestMessage -> 'a ContextualResponse) (req: RequestMessage) =
    match Request.tryResolveTarget req.RequestHead with
    | ValueSome target -> next (target, req)
    | ValueNone -> Response.plainText 400us "Unable to determine target host" |> toContextual

/// Handles CONNECT requests by establishing a tunnel using provided factory.
let tunnel<'Tunnel, 'T when 'T :> ITunnelAware<'Tunnel, 'T>> (factory: Target -> _ ValueTask) =
    whenMatch (fun req -> req.RequestHead.RequestLine.Method = HttpMethod.Connect)
    <| resolveTarget (fun (target, _) ->
        ValueTask.ofTask
        <| task {
            let ctx = new 'T()

            try
                let! tunnel = factory target
                return Response.empty 200us, ctx.WithTunnel tunnel
            with
            | :? IOException -> return Response.emptyConnectionClose HttpStatusCode.BadGateway, ctx
            | _ -> return Response.emptyConnectionClose HttpStatusCode.InternalServerError, ctx
        })


/// Drop 'Connection' request field and determine whether client connection can be reused.
let clientConnection req (next: #IClientConnectionAware<_> RequestHandler) =
    let httpVer = req.RequestHead.RequestLine.Version
    let connField, requestFields = TryPop<Connection> req.RequestHead.Fields

    let keepAlive = connField |> Option.map fst |> Connection.isPersistent httpVer

    ValueTask.ofTask
    <| task {
        let! resp, ctx = next.Invoke { req with RequestMessage.RequestHead.Fields = requestFields }

        let ctx' = ctx.WithKeepClientConnection keepAlive
        let fields = resp.ResponseHead.Fields |> TryPop<Connection> |> snd
        let connIdx = connField |> Option.map snd |> Option.defaultValue fields.Length

        let fields' =
            Connection.makeField httpVer keepAlive
            |> ValueOption.map (List.insertAt connIdx >> (|>) fields)
            |> ValueOption.defaultValue fields

        let responseHead =
            { resp.ResponseHead with
                Fields = fields'
                ResponseMessageHead.StatusLine.Version = httpVer }

        return { resp with ResponseHead = responseHead }, ctx'
    }


/// Drop 'Connection' response field and determine whether upstream connection can be reused.
let upstreamConnection req (next: #IUpstreamConnectionAware<_> RequestHandler) =
    ValueTask.ofTask
    <| task {
        let! resp, ctx = next.Invoke req
        let httpVer = resp.ResponseHead.StatusLine.Version
        let connField, respFields = TryPop<Connection> resp.ResponseHead.Fields

        let keepAlive =
            resp.ResponseHead.StatusLine.Code < 300us
            && connField |> Option.map fst |> Connection.isPersistent httpVer

        return { resp with ResponseMessage.ResponseHead.Fields = respFields }, ctx.WithKeepUpstreamConnection keepAlive
    }

/// Add or update 'Via' response and request field.
let viaField hop req (next: _ RequestHandler) =
    let inline appendHop fields = Via.append hop fields

    ValueTask.ofTask
    <| task {
        let! resp, ctx =
            next.Invoke
                { req with
                    RequestMessage.RequestHead.Fields = appendHop req.RequestHead.Fields }

        return
            { resp with
                ResponseMessage.ResponseHead.Fields = appendHop resp.ResponseHead.Fields },
            ctx
    }

/// Update 'MaxForwards' header field value in request message before invoking the next handler or produce
/// a trace response if value is zero.
let maxForwards (req: RequestMessage) (next: _ RequestHandler) =
    let method = req.RequestHead.RequestLine.Method

    if not (method = HttpMethod.Trace || method = HttpMethod.Options) then
        next.Invoke req
    else
        match TryPop<MaxForwards> req.RequestHead.Fields with
        | Some({ MaxForwards = 0u }, _), _ -> Response.trace req |> toContextual
        | Some({ MaxForwards = n }, i), fields ->
            next.Invoke
                { req with
                    RequestMessage.RequestHead.Fields = List.insertAt i (FieldOf { MaxForwards = n - 1u }) fields }
        | None, _ -> next.Invoke req

let requestVersionHttp1 (req: RequestMessage) (next: _ RequestHandler) =
    match req.RequestHead.RequestLine.Version with
    | v when v = HTTP11 || v = HTTP10 -> next.Invoke req
    | _ -> Response.emptyStatus HttpStatusCode.HttpVersionNotSupported |> toContextual
