namespace FryProxy.Http

open System.Collections.Generic
open System.IO
open System.IO.Pipelines
open System.Threading.Tasks
open FryProxy.IO

[<Struct>]
type ChunkBody =
    | Content of Bytes: IByteBuffer
    | Trailer of Fields: Field list

[<Struct>]
type Chunk = { Header: ChunkHeader; Body: ChunkBody }

module Chunk =

    /// Create a chunk from a byte buffer, using the buffer's size as the chunk size.
    let ofBuffer (buf: IByteBuffer) =
        { Header = { Size = buf.Size; Extensions = [] }; Body = Content buf }

    /// Create a chunk with a trailing header.
    let ofTrailer (fields: Field list) =
        { Header = { Size = 0UL; Extensions = [] }; Body = Trailer fields }

    /// Create an empty, trailing chunk.
    let empty = { Header = { Size = 0UL; Extensions = [] }; Body = Trailer [] }

    /// Write a chunk to a stream copying its body from the buffer.
    /// The number of copied bytes is determined by the chunk header.
    let write (chunk: Chunk) (wr: StreamWriter) =
        task {
            do! wr.WriteLineAsync(chunk.Header.Encode())

            match chunk.Body with
            | Content bytes ->
                do! wr.FlushAsync()
                do! bytes.WriteAsync(wr.BaseStream)
            | Trailer fields ->
                for field in fields do
                    do! wr.WriteLineAsync(field.Encode())

            do! wr.WriteLineAsync()
        }

    /// Encode a chunk to the pipe writer, including its header, body, and final line break.
    let encodeToPipeAsync (chunk: Chunk) =
        pipeWriter {
            do! ChunkHeader.encodeToPipe chunk.Header

            do!
                match chunk.Body with
                | Content bytes -> bytes.CopyToAsync
                | Trailer fields -> WriterTask.ofEncoder <| Field.encodeListToPipe fields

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
