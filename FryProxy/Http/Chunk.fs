namespace FryProxy.Http

open System.Collections.Generic
open System.IO.Pipelines
open System.Threading.Tasks
open FryProxy.IO

[<Struct>]
type ChunkBody =
    | Content of Bytes: IByteSource
    | Trailer of Fields: Field list

[<Struct>]
type Chunk = { ChunkHeader: ChunkHeader; Body: ChunkBody }

module Chunk =

    /// Create a chunk from a byte source, using the source's size as the chunk size.
    let ofBuffer (buf: IByteSource) =
        { ChunkHeader = { Size = buf.Size; Extensions = [] }; Body = Content buf }

    /// Create a chunk with a trailing header.
    let ofTrailer (fields: Field list) =
        { ChunkHeader = { Size = 0UL; Extensions = [] }; Body = Trailer fields }

    /// Create an empty, trailing chunk.
    let empty = { ChunkHeader = { Size = 0UL; Extensions = [] }; Body = Trailer [] }

    /// Encode a chunk to the pipe writer, including its header, body, and final line break.
    let encodeToPipeAsync (chunk: Chunk) =
        pipeWriter {
            do! ChunkHeader.encodeToPipe chunk.ChunkHeader

            do!
                match chunk.Body with
                | Trailer fields -> WriterTask.ofEncoder <| Field.encodeListToPipe fields
                | Content bytes -> bytes.CopyToPipeAsync

            return Tokens.LineBreak
        }

    /// Encode chunks in sequence to a pipe writer, stopping after a cancelled or completed flush.
    /// Returns the last flush result, or a default result when the sequence is empty.
    let encodeSequenceToPipeAsync (chunks: Chunk IAsyncEnumerable) (pw: PipeWriter) : FlushResult ValueTask =
        ValueTask.ofTask
        <| task {
            use it = chunks.GetAsyncEnumerator()
            let mutable lastResult = FlushResult()

            let canContinue hasNext =
                hasNext && not (lastResult.IsCanceled || lastResult.IsCompleted)

            let loop = it.MoveNextAsync >> ValueTask.map canContinue

            while! loop () do
                match! encodeToPipeAsync it.Current pw with
                | result -> lastResult <- result

            return lastResult
        }
