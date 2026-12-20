[<RequireQualifiedAccess>]
module FryProxy.Http.Parse

open System
open System.Buffers
open System.Linq
open System.Text
open FryProxy.Extension
open FryProxy.IO.BufferedParser
open Microsoft.FSharp.Core

/// Parser of UTF8 encoded line terminated with a line break (included).
let utf8Line = Parser.decodeThrough '\n'B (fun bytes -> Encoding.UTF8.GetString(&bytes))


/// Consume a decoded value.
let decodeLine decode =
    utf8Line |> Parser.flatmap decode |> Parser.commit

let private whiteSpaceBytes = [| ' 'B; '\t'B; '\n'B; '\v'B; '\f'B; '\r'B |]

let private isBlank (seq: byte ReadOnlySequence) =
    let mutable reader = SequenceReader(seq)
    let mutable prefix = ReadOnlySequence.Empty
    let mutable blank = true
    
    while blank && reader.TryReadToAny(&prefix, whiteSpaceBytes) do
        blank <- prefix.IsEmpty

    blank && reader.End

/// Consume and ignore empty line.
let emptyLine: unit Parser =
    Parser.decodeThrough '\n'B isBlank
    |> Parser.must "empty" id
    |> Parser.commit
    |> Parser.ignore

/// Consume a single HTTP field.
let field: Field Parser =
    bufferedParser {
        let! name, value =
            Parser.decodeThrough '\n'B Field.trySplitNameValue
            |> Parser.flatmap id
            |> Parser.commit

        let! folds =
            Parser.decodeThrough '\n'B Field.tryFoldedLine
            |> Parser.flatmap id
            |> Parser.eager
            |> Parser.commit

        return String.Join(Tokens.WS, value :: folds).Trim() |> Field.create name
    }

/// Consume sequence of HTTP fields.
let fields: Parser<Field list> = field |> Parser.eager

/// Consume HTTP request first line.
let requestLine: Parser<RequestLine> =
    Parser.decodeThrough '\n'B (RequestLine.tryParse >> voption.toOption)
    |> Parser.flatmap id
    |> Parser.commit

/// Consume HTTP response first line.
let statusLine: Parser<StatusLine> =
    decodeLine (StatusLine.tryDecode >> voption.toOption)

/// Consume "Continue" status line.
let continueLine: Parser<StatusLine> =
    let tryContinueLine =
        StatusLine.tryDecode
        >> ValueOption.bind (fun line -> if line.Code = 100us then ValueSome line else ValueNone)
        >> ValueOption.toOption

    bufferedParser {
        let! line = decodeLine tryContinueLine
        do! emptyLine
        return line
    }

let parseHeader lineParser =
    bufferedParser {
        let! line = lineParser
        let! fields = fields
        return { StartLine = line; Fields = fields }
    }

/// Consume request line and HTTP headers.
let requestHeader: RequestHeader Parser = parseHeader requestLine

/// Consume response line and HTTP headers.
let responseHeader: ResponseHeader Parser = parseHeader statusLine

/// Consume chunk size and list of extensions preceding its content.
let chunkHeader: ChunkHeader Parser = decodeLine ChunkHeader.tryDecode

/// Consume single HTTP chunk.
let chunk: Chunk Parser =
    bufferedParser {
        let! header = chunkHeader

        let! body =
            if header.Size = 0UL then
                fields |> Parser.map Trailer
            else
                Parser.bytes header.Size |> Parser.map Content

        return { Header = header; Body = body }
    }

/// Parse chunked content.
let chunkedBody: MessageBody Parser =
    let someChunk =
        bufferedParser {
            let! c = chunk
            return ValueSome struct (c.Header.Size, c)
        }

    let tryChunk (prev: uint64 voption) =
        match prev with
        | ValueNone -> someChunk
        | ValueSome size ->
            bufferedParser {
                do! emptyLine

                if size = 0UL then return ValueNone else return! someChunk
            }

    Parser.unfold tryChunk |> Parser.map (fun enum -> enum.Select sndv |> Chunked)

let parseMessage headerParser : _ Message Parser =
    bufferedParser {
        let! header = headerParser

        do! emptyLine

        let! body =
            match header.Fields with
            | Message.HasContentLength n when n > 0UL -> Parser.bytes n |> Parser.map Sized
            | Message.HasChunkedEncoding -> chunkedBody
            | _ -> Parser.unit Empty

        return { Header = header; Body = body }
    }

/// Consume HTTP request message.
let request: RequestMessage Parser = parseMessage requestHeader

/// Consume HTTP response message.
let response: ResponseMessage Parser = parseMessage responseHeader
