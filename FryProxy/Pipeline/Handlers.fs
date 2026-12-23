module FryProxy.Pipeline.Handlers

open System
open System.IO
open System.Net
open System.Net.Sockets
open System.Threading.Tasks
open FryProxy
open FryProxy.Http
open FryProxy.Http.Fields
open FryProxy.IO
open FryProxy.IO.BufferedParser
open FryProxy.Pipeline.Failures
open FryProxy.Pipeline.RequestHandler


#nowarn "0064"
let inline connectionAware () : #IClientConnectionAware<'T> & #IUpstreamConnectionAware<'T> = new 'T()

let inline failureResponse code message =
    let ctx = connectionAware ()
    let resp = Response.plainText (uint16 code) message

    match resp.Header.StartLine.Code with
    | status when status >= 500us -> resp, ctx.WithKeepUpstreamConnection false
    | status when status >= 400us -> Message.withField Connection.CloseField resp, ctx.WithKeepClientConnection false
    | _ -> resp, ctx

/// Prompt before sending the request body and send it only after receiving the confirmation ("Continue").
/// Also, convert IO and parsing errors to failures with a status code.
let writeRequestPrompt (client: IConnection) (req: RequestMessage) (server: IConnection) =
    task {
        use serverWriter = Message.writer server.Stream

        let promptServer () =
            task {
                try
                    do! Message.writeHeader req.Header serverWriter
                    do! serverWriter.FlushAsync()
                with
                | :? IOTimeoutException -> do gatewayTimeout "sending request header"
                | :? IOException as err -> do serviceUnavailable <| fmtFailure "sending request header" err

                try
                    let! line = Parse.continueLine |> Parser.run server.Reader
                    return ValueSome line
                with
                | :? ParseError -> return ValueNone
                | ReaderError(:? IOTimeoutException) -> return gatewayTimeout "reading 'Continue' line"
                | ReaderError(:? IOException as err) ->
                    return serviceUnavailable <| fmtFailure "reading 'Continue' line" err
            }

        let transferBody (line: StatusLine) =
            task {
                use clientWriter = Message.writer client.Stream
                do! clientWriter.WriteLineAsync(StartLine.encode line)
                do! clientWriter.WriteLineAsync()
                do! clientWriter.FlushAsync()

                try
                    do! Message.writeBody req.Body serverWriter
                with
                | ParseError err -> return badRequest $"Malformed request body: {err}"
                | ReaderError(:? ReadTimeoutException) -> return requestTimeout "reading request body"
                | ReaderError(:? IOException as err) -> return badRequest <| fmtFailure "reading request body" err
                | :? WriteTimeoutException -> return gatewayTimeout "sending request body"
                | :? IOException as err -> return badGateway <| fmtFailure "sending request body" err
            }

        match! promptServer () with
        | ValueNone -> return ()
        | ValueSome line -> return! transferBody line
    }

/// Write request message to buffered stream and convert IO errors to failures with a status code.
let writeRequestPlain (req: RequestMessage) (server: IConnection) =
    task {
        try
            do! Message.encodeToPipeAsync req server.Writer |> ValueTask.ignore<_>
        with
        | ParseError err -> return badRequest $"Malformed request body: {err}"
        | ReaderError(:? ReadTimeoutException) -> return requestTimeout "reading request body"
        | ReaderError(:? IOException as err) -> return badRequest <| fmtFailure "reading request body" err
        | :? WriteTimeoutException -> return gatewayTimeout "sending request body"
        | :? IOException as err -> return badGateway <| fmtFailure "sending request body" err
    }

/// Choose how to write a request depending on "Expect" header field value.
let writeRequestResolvingExpectation (client: IConnection) (req: RequestMessage) (server: IConnection) =
    match TryFind<Expect> req.Header.Fields with
    | Some f when f.IsContinue -> writeRequestPrompt client req server
    | Some f -> pipelineFailure HttpStatusCode.ExpectationFailed $"Unsupported 'Expect' values: {f.Expect}"
    | None -> writeRequestPlain req server

/// Parse response message from the buffer and convert IO and parsing errors to failures with a status code.
let readResponse (connection: IConnection) =
    ValueTask.ofTask
    <| task {
        try
            return! Parse.response |> Parser.run connection.Reader
        with
        | ReaderError(:? ReadTimeoutException) -> return gatewayTimeout "reading response"
        | ReaderError(:? IOException as err) -> return badGateway <| fmtFailure "reading response" err
        | ParseError err -> return badGateway $"Received malformed HTTP response message: {err}"
    }

/// Parse request message from the buffer and convert IO and parsing errors to failures with a status code.
let readRequest (connection: IConnection) =
    task {
        try
            return! Parse.request |> Parser.run connection.Reader
        with
        | ReaderError(:? ReadTimeoutException) -> return requestTimeout "reading request"
        | ReaderError(:? IOException as err) -> return badRequest <| fmtFailure "reading request" err
        | ParseError err -> return badRequest $"Received malformed HTTP request message: {err}"
    }

/// <summary> Send a request to the original destination and read the response. </summary>
/// <param name="connect"> Establishes buffered connection to request target. </param>
/// <param name="writeRequest"> Writes a request message to the server buffered stream. </param>
/// <returns> Response message. </returns>
let reverseProxy (connect: Target -> IPooledConnection ValueTask) writeRequest =
    let tryConnect target =
        task {
            try
                return! connect target
            with
            | :? OperationCanceledException -> return gatewayTimeout $"connecting to {target}"
            | :? IOException as ier ->
                match ier.InnerException with
                | :? SocketException as se when se.SocketErrorCode = SocketError.TimedOut ->
                    return gatewayTimeout $"connecting to {target}"
                | _ -> return serviceUnavailable <| fmtFailure $"connecting to {target}" ier
        }

    let exchange (target, request) =
        ValueTask.ofTask
        <| task {
            try
                let! rb = tryConnect target
                do! writeRequest request rb
                return! (readResponse |> withContext) rb
            with PipelineFailure(code, msg) ->
                return failureResponse code msg
        }

    Middleware.resolveTarget exchange

/// Read a request, run it through a pipeline to produce a response and write it back.
/// Return response context produced by pipeline as a result.
let executePipelineIO (pipeline: 'ctx RequestHandler) (client: IConnection) =
    let respond () =
        task {
            try
                let! request = readRequest client
                return! pipeline.Invoke request
            with
            | PipelineFailure(code, msg) -> return failureResponse code msg
            | err ->
                return
                    failureResponse
                    <| HttpStatusCode.InternalServerError
                    <| fmtFailure "processing request" err
        }

    task {
        let! response, ctx = respond ()
        do! Message.encodeToPipeAsync response client.Writer |> ValueTask.ignore<_>
        return ctx
    }

/// <summary>
/// Serve the incoming request passing it through the chain of handlers using reverse proxy as the innermost one.
/// </summary>
/// <param name="connect">used by reverse proxy to establish a connection to request target</param>
/// <param name="chain">intermediate handlers</param>
/// <param name="client">client transport connection</param>
/// <returns>flag indicating whether client connection can remain open</returns>
let proxyHttpMessage
    (connect: Target -> IPooledConnection ValueTask)
    (chain: _ RequestHandlerChain)
    (client: IConnection)
    =
    task {
        let mutable serverConn = Connection.Empty

        let establishScopedConnection target =
            ValueTask.ofTask
            <| task {
                let! conn = connect target
                do serverConn <- conn
                return conn
            }

        let reverseHandler =
            reverseProxy
            <| establishScopedConnection
            <| writeRequestResolvingExpectation client

        let completeChain =
            Middleware.requestVersion
            +> Middleware.clientConnection
            +> Middleware.upstreamConnection
            +> chain

        let handler = completeChain.Seal(reverseHandler)

        let mutable keepUpstream = false

        try
            let! ctx = executePipelineIO handler client
            keepUpstream <- ctx.KeepUpstreamConnection
            return ctx
        finally
            if not keepUpstream then
                do serverConn.Close()
            else
                do serverConn.Dispose()
    }
