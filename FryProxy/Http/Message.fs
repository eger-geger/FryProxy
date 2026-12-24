namespace FryProxy.Http

open System
open System.Buffers
open System.Collections.Generic
open System.IO
open System.IO.Pipelines
open System.Threading
open System.Threading.Tasks
open FryProxy.IO
open FryProxy.Http.Fields

[<Struct>]
type 'L MessageHeader when 'L :> StartLine = { StartLine: 'L; Fields: Field list }

type ResponseHeader = StatusLine MessageHeader
type RequestHeader = RequestLine MessageHeader

[<Struct>]
type MessageBody =
    | Empty
    | Sized of Content: IByteBuffer
    | Chunked of Chunks: Chunk IAsyncEnumerable

[<Struct>]
type 'L Message when 'L :> StartLine = { Header: 'L MessageHeader; Body: MessageBody }

type RequestMessage = RequestLine Message
type ResponseMessage = StatusLine Message

[<RequireQualifiedAccess>]
module MessageBody =

    /// Read complete message body into a buffer.
    let read body =
        match body with
        | Empty -> ValueTask.FromResult(ReadOnlyMemory.Empty)
        | Sized buff -> buff.ReadAsync() |> Task.map ReadOnlyMemory |> ValueTask.ofTask
        | Chunked chunks ->
            ValueTask.ofTask
            <| task {
                use msm = new MemoryStream()
                use itr = chunks.GetAsyncEnumerator()

                while! itr.MoveNextAsync() do
                    match itr.Current.Body with
                    | Content buff -> do! buff.CopyToAsync(msm)
                    | Trailer _ -> ()

                return ReadOnlyMemory(msm.ToArray())
            }

    /// Construct chunked body from synchronous sequence of chunks.
    let chunkedFromSeq (chunks: Chunk seq) : MessageBody =
        let asyncEnumerator (ct: CancellationToken) (itr: _ IEnumerator) =
            { new IAsyncEnumerator<_> with
                member _.Current = itr.Current

                member _.MoveNextAsync() =
                    if ct.IsCancellationRequested then
                        ValueTask.FromCanceled<_>(ct)
                    else
                        itr.MoveNext() |> ValueTask.FromResult

                member _.DisposeAsync() =
                    try
                        itr.Dispose()
                        ValueTask.CompletedTask
                    with err ->
                        ValueTask.FromException(err) }

        let asyncEnumerable =
            { new IAsyncEnumerable<Chunk> with
                member _.GetAsyncEnumerator(cancellationToken) =
                    chunks.GetEnumerator() |> asyncEnumerator cancellationToken }

        Chunked asyncEnumerable

[<RequireQualifiedAccess>]
module Message =

    /// Replace or add a header field in/to a message.
    let withField (fld: Field) (msg: _ Message) =
        let fields = msg.Header.Fields

        let fields' =
            match fields |> List.tryFindIndex (fun f -> f.Name = f.Name) with
            | Some i -> List.updateAt i fld fields
            | None -> fields @ [ fld ]

        { msg with Header.Fields = fields' }

    /// Replace or add a model-defined field in/to a message.
    let withFieldOf (fld: #IFieldModel<_>) = withField (FieldOf fld)

    /// Removes all header fields with a name from the message.
    let withoutField name (msg: _ Message) =
        { msg with
            Header.Fields = msg.Header.Fields |> List.filter (fun f -> f.Name <> name) }

    /// Encode the start line, fields, and terminating empty line to a buffer writer without flushing it.
    let encodeHeaderToPipe (header: 'a MessageHeader) (writer: byte IBufferWriter) =
        match box header.StartLine with
        | :? RequestLine as line -> RequestLine.encodeToPipe line writer
        | :? StatusLine as line -> StatusLine.encodeToPipe line writer
        | _ -> invalidArg (nameof header) "Unsupported message start line type."

        Field.encodeListToPipe header.Fields writer

        do writer.Advance <| Tokens.encodeLineBreak (writer.GetSpan(2)) 0


    /// Encode a message body to a pipe writer and return its final flush result.
    let inline encodeBodyToPipeAsync body pw =
        match body with
        | Empty -> ValueTask.FromResult <| FlushResult()
        | Sized content -> content.CopyToAsync pw
        | Chunked(chunks) -> Chunk.encodeSequenceToPipeAsync chunks pw

    /// Encode a complete message to a pipe writer, flushing the header before encoding the body.
    /// Returns the final flush result and does not complete the writer.
    let inline encodeToPipeAsync (message: 'a Message) =
        pipeWriter {
            do! encodeHeaderToPipe message.Header
            do! (fun (pw: PipeWriter) -> pw.FlushAsync())
            return! encodeBodyToPipeAsync message.Body
        }

    /// Matches upfront known content of non-zero size
    let (|HasContentLength|_|) fields =
        ContentLength.TryFind fields
        |> Option.map (_.ContentLength)
        |> Option.bind (fun l -> if l > 0UL then Some l else None)

    /// Matches content split into variable-sized chunks
    let (|HasChunkedEncoding|_|) fields =
        let encoding =
            TransferEncoding.TryFind fields
            |> Option.map (_.TransferEncoding)
            |> Option.bind List.tryLast

        match encoding with
        | Some "chunked" -> Some HasChunkedEncoding
        | _ -> None


    /// Serialize a header to memory.
    let serializeHeader (header: 'a MessageHeader) =
        let writer = ArrayBufferWriter<byte>()
        encodeHeaderToPipe header writer
        writer.WrittenSpan.ToArray()
