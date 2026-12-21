namespace FryProxy.Http

open System.IO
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
