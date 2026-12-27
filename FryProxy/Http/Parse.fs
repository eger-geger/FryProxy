[<RequireQualifiedAccess>]
module FryProxy.Http.Parse

open System
open System.Linq
open FryProxy.Extension
open FryProxy.IO.BufferedParser
open Microsoft.FSharp.Core

/// Consume and ignore empty line.
let emptyLine: unit Parser =
    Parser.decodeThrough '\n'B Tokens.isBlank
    |> Parser.must "empty" id
    |> Parser.commit
    |> Parser.ignore

/// Consume a single HTTP field.
let field: Field Parser =
    bufferedParser {
        let! name, value =
            Parser.decodeThrough '\n'B Field.trySplitNameValue
            |> Parser.requireValue
            |> Parser.commit

        let! folds =
            Parser.decodeThrough '\n'B Field.tryFoldedLine
            |> Parser.requireValue
            |> Parser.eager
            |> Parser.commit

        return String.Join(Tokens.WS, value :: folds).Trim() |> Field.create name
    }

/// Consume sequence of HTTP fields.
let fields: Parser<Field list> = field |> Parser.eager

/// Consume a single HTTP field and add it to the given field list.
let typedField (list: FieldList) : unit Parser =
    let takeField =
        Parser.decodeThrough '\n'B list.TryParse
        |> Parser.map (function
            | Ok _ -> ()
            | Error status -> raise (ParseError(status.ToString())))
        |> Parser.commit

    let tryTakeFoldedValue =
        Parser.decodeThrough '\n'B list.TryParseFoldedValue
        |> Parser.bind (function
            | Ok true -> Parser.unit true |> Parser.commit
            | Ok false -> Parser.unit false |> Parser.reset
            | Error status -> raise (ParseError(status.ToString())))

    bufferedParser {
        do! takeField

        while! tryTakeFoldedValue do
            ()
    }

/// Consumes a list of HTTP fields and adds them to the given field list.
let inline fieldList list : unit Parser =
    typedField list |> Parser.eager |> Parser.ignore

/// Consume HTTP request first line.
let requestLine: Parser<RequestLine> =
    Parser.decodeThrough '\n'B RequestLine.tryParse
    |> Parser.requireValue
    |> Parser.commit

/// Consume HTTP response first line.
let statusLine: StatusLine Parser =
    Parser.decodeThrough '\n'B StatusLine.tryParse
    |> Parser.requireValue
    |> Parser.commit

/// Consume "Continue" status line.
let continueLine: Parser<StatusLine> =
    let tryContinueLine =
        StatusLine.tryParse
        >> ValueOption.bind (fun line -> if line.Code = 100us then ValueSome line else ValueNone)

    bufferedParser {
        let! line =
            Parser.decodeThrough '\n'B tryContinueLine
            |> Parser.requireValue
            |> Parser.commit

        do! emptyLine
        return line
    }

/// Consume request line and HTTP headers.
let requestHeader: RequestMessageHead Parser =
    bufferedParser {
        let! line = requestLine
        let! fields = fields
        return { RequestLine = line; Fields = fields }
    }

/// Consume response line and HTTP headers.
let responseHeader: ResponseMessageHead Parser =
    bufferedParser {
        let! line = statusLine
        let! fields = fields
        return { StatusLine = line; Fields = fields }
    }

/// Consume chunk size and list of extensions preceding its content.
let chunkHeader: ChunkHeader Parser =
    Parser.decodeThrough '\n'B ChunkHeader.tryParse
    |> Parser.requireValue
    |> Parser.commit

/// Consume single HTTP chunk.
let chunk: Chunk Parser =
    bufferedParser {
        let! header = chunkHeader

        let! body =
            if header.Size = 0UL then
                fields |> Parser.map Trailer
            else
                Parser.bytes header.Size |> Parser.map Content

        return { ChunkHeader = header; Body = body }
    }

/// Parse chunked content.
let chunkedBody: MessageBody Parser =
    let someChunk =
        bufferedParser {
            let! c = chunk
            return ValueSome struct (c.ChunkHeader.Size, c)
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

let private parseBody fields =
    match fields with
    | Message.HasContentLength n when n > 0UL -> Parser.bytes n |> Parser.map Sized
    | Message.HasChunkedEncoding -> chunkedBody
    | _ -> Parser.unit Empty

/// Consume HTTP request message.
let request: RequestMessage Parser =
    bufferedParser {
        let! header = requestHeader
        do! emptyLine
        let! body = parseBody header.Fields
        return { RequestHead = header; Body = body }
    }

/// Consume HTTP response message.
let response: ResponseMessage Parser =
    bufferedParser {
        let! header = responseHeader
        do! emptyLine
        let! body = parseBody header.Fields
        return { ResponseHead = header; Body = body }
    }
