module FryProxy.Pipeline.Http2Handler

open System.Net.Http
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open FryProxy.Extension
open FryProxy.Http
open FryProxy.Http2
open FryProxy.Http.Fields
open FryProxy.Http2.Fields
open FryProxy.Http2.Frames
open FryProxy.Http2.Hpack
open FryProxy.IO
open FryProxy.IO.BufferedParser
open System.Diagnostics

let private trace (msg: string) = Trace.TraceInformation(msg)

[<Literal>]
let maxFrameSize = FrameSize.Min

[<TailCall>]
let rec private applyEvents (events: ConnectionEvent ChannelReader) conn =
    match events.TryRead() with
    | true, event ->
        trace $"Applying connection event {event}"
        applyEvents events (ServerConnection.applyEvent conn event)
    | false, _ -> conn

/// Applies all queued connection feedback events before processing a parsed frame.
let transitionConnectionState events conn frame =
    ServerConnection.transition (applyEvents events conn) frame


let tryParseConnectionFrame transition state : ConnectionStateTransition voption Parser =
    let cnx = state |> ValueOption.defaultValue ConnectionState.Empty

    Parse.frame maxFrameSize |> Parser.map (fun f -> ValueSome(transition cnx f))

let tryDecodeRequestLine fields =
    let path, rem = TryPop<Path> fields
    let method, rem = TryPop<Method> rem
    let authority, rem = TryPop<Authority> rem
    let _, rem = TryPop<Scheme> rem

    match struct (method, authority, path) with
    | Some({ Method = m }, _), Some({ Authority = a }, _), Some({ Path = p }, _) when m <> HttpMethod.Connect ->
        ValueSome({ Method = m; Target = p; Version = HTTP2 }, FieldOf { Host = a } :: rem)
    | Some({ Method = m }, _), Some({ Authority = a }, _), Option.None when m = HttpMethod.Connect ->
        ValueSome({ Method = m; Target = a; Version = HTTP2 }, FieldOf { Host = a } :: rem)
    | Some({ Method = m }, _), Some({ Authority = a }, _), Option.None when m = HttpMethod.Options ->
        ValueSome({ Method = m; Target = "*"; Version = HTTP2 }, FieldOf { Host = a } :: rem)
    | _ -> ValueNone

let tryCreateRequestMessage (fields: FieldPack list) (chunkReader: ChannelReader<Chunk>) : RequestMessage ValueOption =
    let rawFields = fields |> List.map FieldPack.field

    let body =
        if chunkReader.Completion.IsCompleted then
            Empty
        else
            Chunked(chunkReader.ReadAllAsync())

    let rawFields =
        if body.IsChunked then
            let rawFields = rawFields |> List.filter (fun f -> f.Name <> "content-length")
            FieldOf { TransferEncoding = [ "chunked" ] } :: rawFields
        else
            rawFields

    rawFields
    |> tryDecodeRequestLine
    |> ValueOption.map (fun (rl, fields) ->
        { RequestHead = { RequestLine = { rl with Version = HTTP11 }; Fields = fields }
          Body = body })

let private reply
    (pipeline: 'ctx RequestHandler)
    (chan: ChannelWriter<OutboundMessage>)
    (cancel: CancellationToken)
    (h2s: HttpStream)
    (req: RequestMessage)
    =
    task {
        trace $"[REPLY] sending #{h2s.Id} request to upstream"
        let! response, _ = pipeline.Invoke(req)

        let status = FieldOf { Status = response.ResponseHead.StatusLine.Code }

        if not cancel.IsCancellationRequested then
            trace $"[REPLY] sending status={status} to #{h2s.Id} flow control"
            do! chan.WriteAsync(OutboundMessage.Headers(h2s.Id, status :: response.ResponseHead.Fields))

        let! body = MessageBody.read response.Body

        trace $"[REPLY] consuming [{body.Length}] from #{h2s.Id} flow control"
        let chunks = h2s.OutboundWindow.SliceAsync(body).GetAsyncEnumerator(cancel)

        while! chunks.MoveNextAsync() do
            trace $"[REPLY] consumed [{chunks.Current.Length}] from #{h2s.Id} flow control"
            let data = Frame.binaryData h2s.Id chunks.Current
            trace $"[REPLY] sending data={data} to #{h2s.Id}"
            do! chan.WriteAsync(OutboundMessage.Frame data, cancel)

        let lastChunk = Frame.emptyData h2s.Id |> Frame.withFlags DataFlags.END_STREAM
        do! chan.WriteAsync(OutboundMessage.Frame lastChunk, cancel)
    }

let private executePipelineCore
    (pipeline: 'ctx RequestHandler)
    (client: IConnection)
    (responses: OutboundMessage Channel)
    (events: ConnectionEvent Channel)
    =
    task {
        use connectionCts = new CancellationTokenSource()
        let mutable lastStreamId = 0u
        let mutable requestBodyFrames = Map.empty<StreamId, Channel<Chunk>>

        let mutable responders =
            Map.empty<StreamId, struct (Task * CancellationTokenSource)>

        let replyTo = reply pipeline responses.Writer

        let! frameSeq =
            (transitionConnectionState events.Reader)
            |> tryParseConnectionFrame
            |> Parser.unfold
            |> Parser.run client.Reader

        let frameEnum = frameSeq.GetAsyncEnumerator(connectionCts.Token)

        // Send initial server SETTINGS frame per RFC 9113
        let initialSettings =
            Frame.settings
                [ Setting.headerTableSize Table.InitialSize
                  Setting.maxFrameSize maxFrameSize
                  Setting.initialWindowSize (uint32 FlowControl.DefaultWindowSize) ]

        do! responses.Writer.WriteAsync(OutboundMessage.Frame initialSettings)

        try
            try
                while! frameEnum.MoveNextAsync() do
                    responders <- Map.filter (fun _ task -> not (fstv task).IsCompleted) responders
                    let struct (conn, transition) = frameEnum.Current
                    lastStreamId <- conn.LastStreamId |> ValueOption.defaultValue 0u
                    trace $"[DEMUX] {transition}"

                    match transition with
                    | None -> do ()
                    | ConnectionError code ->
                        let lastSid = conn.LastStreamId |> ValueOption.defaultValue 0u
                        let goAway = Frame.goAway lastSid code
                        do! responses.Writer.WriteAsync(OutboundMessage.Frame goAway, connectionCts.Token)
                        do responses.Writer.Complete()
                        do! frameEnum.DisposeAsync()
                    | StreamError(sid, code, discard) ->
                        match responders |> Map.tryFind sid with
                        | Some(_, cts) ->
                            use source = cts
                            do source.Cancel()
                            responders <- Map.remove sid responders
                        | Option.None -> ()

                        let rst = Frame.reset sid code
                        do! responses.Writer.WriteAsync(OutboundMessage.Frame rst, connectionCts.Token)
                        do! discard.DiscardAsync()
                    | TransitionResult.StreamClosed sid ->
                        match responders |> Map.tryFind sid with
                        | Some(_, cts) ->
                            use source = cts
                            do source.Cancel()
                            responders <- Map.remove sid responders
                        | Option.None -> ()
                    | PingRequest bytes ->
                        let pong = Frame.ping bytes |> Frame.withFlags PingFlags.ACK
                        do! responses.Writer.WriteAsync(OutboundMessage.Frame pong, connectionCts.Token)
                    | MessageBody(h2s, content) ->
                        let chunks = Map.find h2s.Id requestBodyFrames

                        let notifyWindowReleased size =
                            if size > 0 then
                                let inc = uint32 size
                                do events.Writer.TryWrite(ConnectionEvent.WindowUpdated(h2s.Id, inc)) |> ignore

                                do
                                    responses.Writer.TryWrite(OutboundMessage.Frame(Frame.windowUpdate 0u inc))
                                    |> ignore

                                if h2s.State <> HalfClosedRemote && h2s.State <> Closed then
                                    do
                                        responses.Writer.TryWrite(OutboundMessage.Frame(Frame.windowUpdate h2s.Id inc))
                                        |> ignore

                        let! pooled = PooledByteSource.FromBuffer(content, notifyWindowReleased)
                        do! chunks.Writer.WriteAsync(Chunk.ofBuffer pooled, connectionCts.Token)

                        if h2s.State = HalfClosedRemote || h2s.State = Closed then
                            do! chunks.Writer.WriteAsync(Chunk.empty, connectionCts.Token)
                            do chunks.Writer.Complete()
                            requestBodyFrames <- Map.remove h2s.Id requestBodyFrames
                    | HeaderFields(h2s, fields) ->
                        let streamBodyFrames = Channel.CreateUnbounded<Chunk>()

                        if h2s.State = HalfClosedRemote || h2s.State = Closed then
                            do streamBodyFrames.Writer.Complete()
                        else
                            requestBodyFrames <- Map.add h2s.Id streamBodyFrames requestBodyFrames

                        match tryCreateRequestMessage fields streamBodyFrames.Reader with
                        | ValueNone -> trace "[DEMUX] malformed request"
                        | ValueSome message ->
                            trace $"[DEMUX] starting reply for stream={h2s}"
                            let streamCts = CancellationTokenSource.CreateLinkedTokenSource(connectionCts.Token)
                            let task = replyTo streamCts.Token h2s message
                            responders <- Map.add h2s.Id (task, streamCts) responders
                    | TrailerFields(h2s, fields) ->
                        let trailerChunk = fields |> List.map FieldPack.field |> Chunk.ofTrailer

                        let streamBodyFrames = Map.find h2s.Id requestBodyFrames
                        do! streamBodyFrames.Writer.WriteAsync(trailerChunk, connectionCts.Token)

                        if h2s.State = HalfClosedRemote || h2s.State = Closed then
                            do! streamBodyFrames.Writer.WriteAsync(Chunk.empty, connectionCts.Token)
                            do streamBodyFrames.Writer.Complete()
                            requestBodyFrames <- Map.remove h2s.Id requestBodyFrames
                    | ConnectionClose code -> responses.Writer.Complete()
                    | SettingsAck -> ()
                    | ClientSettings settings ->
                        let ackFrame = Frame.settings [] |> Frame.withFlags SettingsFlags.ACK
                        do! responses.Writer.WriteAsync(OutboundMessage.Frame ackFrame, connectionCts.Token)
                    | DiscardBody(data) -> do! data.DiscardAsync()


                do! responders |> Map.values |> Seq.map fstv |> Task.WhenAll
            with
            | :? Parse.FrameSizeError ->
                let goAway = Frame.goAway lastStreamId ErrorCode.FRAME_SIZE_ERROR
                do! responses.Writer.WriteAsync(OutboundMessage.Frame goAway, connectionCts.Token)
                do responses.Writer.Complete()
            | :? ParseError ->
                let goAway = Frame.goAway lastStreamId ErrorCode.PROTOCOL_ERROR
                do! responses.Writer.WriteAsync(OutboundMessage.Frame goAway, connectionCts.Token)
                do responses.Writer.Complete()
        finally
            trace "[DEMUX] === WHILE LOOP EXITED ==="

            try
                trace $"[Cleanup] streamCtx count = {Map.count requestBodyFrames}, inFlight count = {responders.Count}"

                // Complete all pending body channels so in-flight replies can finish
                let clientGone = TaskCanceledException "Client gone"
                do requestBodyFrames |> Map.values |> Seq.iter _.Writer.Complete(clientGone)
                trace "[Cleanup] all pending body channels completed"
            with ex ->
                trace $"[Finally] exception: {ex.Message}"
    }

/// Read a request, run it through a pipeline to produce a response and write it back.
/// Return response context produced by the pipeline as a result.
let executePipelineIO (pipeline: 'ctx RequestHandler) (client: IConnection) =
    task {
        let responses = Channel.CreateUnbounded<OutboundMessage>()
        let events = Channel.CreateUnbounded<ConnectionEvent>()

        let writer = Http2Writer.run <| responses.Reader <| events.Writer <| client.Writer

        let reader =
            task {
                try
                    do! executePipelineCore pipeline client responses events
                finally
                    do ignore <| responses.Writer.TryComplete()
            }

        do! Task.WhenAll(writer :> Task, reader :> Task)
    }
