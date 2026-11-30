module FryProxy.Pipeline.Http2Handler

open System.IO
open System.IO.Pipelines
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
open FryProxy.Pipeline.Failures
open FryProxy.Pipeline.RequestHandler

open System.Diagnostics

let private trace (msg: string) = Trace.TraceInformation(msg)

[<Literal>]
let maxFrameSize = FrameSize.Min // TODO: make configurable

[<TailCall>]
let rec private closeLocalStreams (closedStreams: StreamId ChannelReader) conn =
    match closedStreams.TryRead() with
    | true, sid ->
        trace $"Closing local stream #{sid}"
        closeLocalStreams closedStreams (ServerConnection.closeLocalStream sid conn)
    | false, _ -> conn

/// Closes all locally completed streams before processing a parsed frame.
let transitionConnectionState closedStreams conn frame =
    ServerConnection.transition (closeLocalStreams closedStreams conn) frame


let tryParseConnectionFrame transition state : ConnectionStateTransition voption Parser =
    let cnx = state |> ValueOption.defaultValue ServerConnection.Empty

    Parse.frame maxFrameSize |> Parser.map (fun f -> ValueSome(transition cnx f))

let tryDecodeRequestLine fields =
    let path, rem = TryPop<Path> fields
    let method, rem = TryPop<Method> rem
    let authority, rem = TryPop<Authority> rem
    let _, rem = TryPop<Scheme> rem

    match struct (method, authority, path) with
    | Some({ Method = m }, _), Some({ Authority = a }, _), Some({ Path = p }, _) when m <> HttpMethod.Connect ->
        ValueSome({ Method = m; Target = p; Version = Protocol.Http2 }, FieldOf { Host = a } :: rem)
    | Some({ Method = m }, _), Some({ Authority = a }, _), Option.None when m = HttpMethod.Connect ->
        ValueSome({ Method = m; Target = a; Version = Protocol.Http2 }, FieldOf { Host = a } :: rem)
    | Some({ Method = m }, _), Some({ Authority = a }, _), Option.None when m = HttpMethod.Options ->
        ValueSome({ Method = m; Target = "*"; Version = Protocol.Http2 }, FieldOf { Host = a } :: rem)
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
        { Header = { StartLine = { rl with Version = Protocol.Http11 }; Fields = fields }
          Body = body })

let private reply
    (pipeline: 'ctx RequestHandler)
    (chan: ChannelWriter<OutboundMessage>)
    (cancel: CancellationToken)
    (h2s: H2Stream)
    (req: RequestMessage)
    =
    task {
        trace $"[REPLY] sending #{h2s.Id} request to upstream"
        let! response, _ = pipeline.Invoke(req)

        let status = FieldOf { Status = response.Header.StartLine.Code }

        if not cancel.IsCancellationRequested then
            trace $"[REPLY] sending status={status} to #{h2s.Id} flow control"
            do! chan.WriteAsync(OutboundMessage.Headers(h2s.Id, status :: response.Header.Fields))

        let! body = MessageBody.read response.Body

        trace $"[REPLY] consuming [{body.Length}] from #{h2s.Id} flow control"
        let chunks = h2s.Window.SliceAsync(body).GetAsyncEnumerator(cancel)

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
    (clientBuffer: ReadBuffer)
    (responses: OutboundMessage Channel)
    (closedStreams: StreamId ChannelReader)
    =
    task {
        use connectionCts = new CancellationTokenSource()
        let mutable lastStreamId = 0u
        let mutable requestBodyFrames = Map.empty<StreamId, Channel<Chunk>>

        let mutable responders =
            Map.empty<StreamId, struct (Task * CancellationTokenSource)>

        let replyTo = reply pipeline responses.Writer

        let! frameSeq =
            (transitionConnectionState closedStreams)
            |> tryParseConnectionFrame
            |> Parser.unfold
            |> Parser.run clientBuffer

        let frameEnum = frameSeq.GetAsyncEnumerator(connectionCts.Token)

        // Send initial server SETTINGS frame per RFC 9113
        let initialSettings =
            Frame.settings [ Setting.headerTableSize Table.InitialSize; Setting.maxFrameSize maxFrameSize ]

        do! responses.Writer.WriteAsync(OutboundMessage.Frame initialSettings)

        try
            try
                while! frameEnum.MoveNextAsync() do
                    responders <- Map.filter (fun _ struct (task, _) -> not task.IsCompleted) responders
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
                    | StreamError(sid, code) ->
                        match responders |> Map.tryFind sid with
                        | Some(_, cts) ->
                            use source = cts
                            do source.Cancel()
                            responders <- Map.remove sid responders
                        | Option.None -> ()
                        
                        let rst = Frame.reset sid code
                        do! responses.Writer.WriteAsync(OutboundMessage.Frame rst, connectionCts.Token)
                    | StreamClosed sid ->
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
                        let chunkChan = Map.find h2s.Id requestBodyFrames
                        do! chunkChan.Writer.WriteAsync(Chunk.ofBuffer content, connectionCts.Token)

                        match content with
                        | :? IConsumable as streaming ->
                            trace "[DEMUX] waiting for streaming body to be consumed before advancing"
                            do! streaming.Consumed
                        | _ -> ()

                        if h2s.State = HalfClosedRemote || h2s.State = Closed then
                            do! chunkChan.Writer.WriteAsync(Chunk.empty, connectionCts.Token)
                            do chunkChan.Writer.Complete()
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
                    | DiscardBody(data) -> do! data.WriteAsync(Stream.Null)


                do!
                    responders
                    |> Map.values
                    |> Seq.map (fun struct (task, _) -> task)
                    |> Task.WhenAll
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
let executePipelineIO (pipeline: 'ctx RequestHandler) (clientBuffer: ReadBuffer) =
    task {
        let responses = Channel.CreateUnbounded<OutboundMessage>()
        let closedStreams = Channel.CreateUnbounded<StreamId>()

        let writer =
            Http2Writer.run
            <| responses.Reader
            <| closedStreams.Writer
            <| PipeWriter.Create(clientBuffer.Stream)

        let reader =
            task {
                try
                    do! executePipelineCore pipeline clientBuffer responses closedStreams.Reader
                finally
                    do ignore <| responses.Writer.TryComplete()
            }

        do! Task.WhenAll(writer :> Task, reader :> Task)
    }
