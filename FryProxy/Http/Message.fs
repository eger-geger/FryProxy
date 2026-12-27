namespace FryProxy.Http

open System
open System.Collections.Generic
open System.IO
open System.IO.Pipelines
open System.Threading
open System.Threading.Tasks
open FryProxy.IO
open FryProxy.Http.Fields

[<Struct>]
type MessageBody =
    | Empty
    | Sized of Content: IByteSource
    | Chunked of Chunks: Chunk IAsyncEnumerable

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
                    | Content buff -> do! buff.CopyToStreamAsync(msm)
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

    let internal replaceField (fld: Field) (fields: Field list) =
        match fields |> List.tryFindIndex (fun f -> f.Name = fld.Name) with
        | Some i -> List.updateAt i fld fields
        | None -> fields @ [ fld ]

    let internal removeField name (fields: Field list) =
        fields |> List.filter (fun f -> f.Name <> name)

    /// Encode a message body to a pipe writer and return its final flush result.
    let encodeBodyToPipeAsync (body: MessageBody) (pw: PipeWriter) : FlushResult ValueTask =
        match body with
        | Empty -> ValueTask.FromResult <| FlushResult()
        | Sized content -> content.CopyToPipeAsync pw
        | Chunked(chunks) -> Chunk.encodeSequenceToPipeAsync chunks pw

    /// Matches upfront known content of non-zero size
    let (|HasContentLength|_|) fields =
        ContentLength.TryFind fields
        |> Option.map _.ContentLength
        |> Option.bind (fun l -> if l > 0UL then Some l else None)

    /// Matches content split into variable-sized chunks
    let (|HasChunkedEncoding|_|) fields =
        let encoding =
            TransferEncoding.TryFind fields
            |> Option.map _.TransferEncoding
            |> Option.bind List.tryLast

        match encoding with
        | Some "chunked" -> Some HasChunkedEncoding
        | _ -> None
