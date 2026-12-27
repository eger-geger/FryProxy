namespace FryProxy.Http

open System
open System.Buffers
open Microsoft.FSharp.Core
open System.Text

[<Struct>]
type Field = { Name: string; Value: string }

[<RequireQualifiedAccess>]
module Field =

    let private Names =
        [ "Host"B
          "Content-Length"B
          "Accept"B
          "Accept-Encoding"B
          "Accept-Language"B
          "Authorization"B
          "Cache-Control"B
          "Connection"B
          "Content-Encoding"B
          "Content-Type"B
          "Cookie"B
          "Date"B
          "ETag"B
          "Expect"B
          "If-Modified-Since"B
          "If-None-Match"B
          "Last-Modified"B
          "Location"B
          "Max-Forwards"B
          "Range"B
          "Referer"B
          "Server"B
          "Set-Cookie"B
          "Transfer-Encoding"B
          "User-Agent"B
          "Via"B ]
        |> List.map (fun bytes -> struct (ReadOnlyMemory bytes, Encoding.ASCII.GetString bytes))

    /// Curried factory accepting name and values
    let inline create name value = { Name = name; Value = value }

    /// Split comma-separated field values.
    let splitValues (value: string) =
        value.Split [| ',' |]
        |> Array.map _.Trim()
        |> Array.filter (String.IsNullOrWhiteSpace >> not)
        |> Array.toList

    /// Join multiple field values via comma.
    let inline joinValues (values: string list) = String.Join(", ", values)

    /// Returns whether a byte is SP or HTAB.
    let inline private isSpace (value: byte) = value = ' 'B || value = '\t'B

    /// Returns whether a byte is allowed in an HTTP field value.
    let inline private isValueChar (value: byte) =
        isSpace value || (value >= 0x20uy && value <> 0x7Fuy)

    let inline private tryReadValue (value: byte ReadOnlySequence outref) (reader: byte SequenceReader byref) =
        do ignore <| reader.AdvancePastAny Tokens.SpaceBytes.Span
        value <- Tokens.trimTrailingSpace reader.UnreadSequence
        Tokens.matchAll isValueChar value

    /// Attempt to decode a UTF-8 encoded line as a folded continuation of a field value.
    let tryFoldedLine (line: byte ReadOnlySequence) =
        let line = Tokens.trimLineBreak line

        if
            not line.IsEmpty
            && isSpace line.FirstSpan[0]
            && Tokens.matchAll isValueChar line
        then
            let trimmed = Tokens.trimSpace line
            ValueSome(Encoding.UTF8.GetString(&trimmed))
        else
            ValueNone

    let inline private toLowerAscii (value: byte) =
        if value >= 'A'B && value <= 'Z'B then
            value + 32uy
        else
            value

    let inline private equalsIgnoreCase (name: byte ReadOnlySequence) (bytes: ReadOnlyMemory<byte>) =
        let mutable reader = SequenceReader(name)
        let mutable index = 0
        let mutable value = 0uy
        let mutable matches = true

        while matches && reader.TryRead(&value) do
            matches <- toLowerAscii value = toLowerAscii bytes.Span[index]
            index <- index + 1

        matches

    let inline private decodeName (name: byte ReadOnlySequence) =
        let rec findCanonicalName (names: struct (ReadOnlyMemory<byte> * string) list) : string voption =
            match names with
            | (bytes, canonical) :: rest ->
                if int64 bytes.Length <> name.Length then
                    findCanonicalName rest
                elif equalsIgnoreCase name bytes then
                    ValueSome canonical
                else
                    findCanonicalName rest
            | [] -> ValueNone

        match findCanonicalName Names with
        | ValueSome canonical -> canonical
        | ValueNone -> Encoding.ASCII.GetString(&name)


    /// Split a UTF-8 encoded field line at its first colon, validating the field name and value.
    /// Returns ValueNone when the field line contains invalid syntax.
    let tryParseNameValue (line: byte ReadOnlySequence) =
        let mutable reader = SequenceReader(Tokens.trimLineBreak line)
        let mutable nameBytes = ReadOnlySequence.Empty
        let mutable valueBytes = ReadOnlySequence.Empty

        if
            reader.TryReadTo(&nameBytes, ':'B)
            && not nameBytes.IsEmpty
            && Tokens.isTokenSequence nameBytes
            && tryReadValue &valueBytes &reader
        then
            ValueSome(decodeName nameBytes, Encoding.UTF8.GetString(&valueBytes))
        else
            ValueNone

    /// Attempt to find HTTP header by name.
    let tryFind name (headers: Field list) =
        headers |> List.tryFind (fun h -> h.Name = name)

    /// Add or update a field in a list.
    let upsert (fn: Field Option -> Field Option) fields =
        let tryUpdate (i, f) =
            Some(f) |> fn |> Option.map (fun f' -> (i, f'))

        match fields |> List.indexed |> List.tryPick tryUpdate with
        | Some(i, fld) -> List.updateAt i fld fields
        | None -> fn None |> Option.map (fun f -> f :: fields) |> Option.defaultValue fields

    /// Encode an HTTP field and its line break into a buffer writer without flushing.
    let inline encodeToPipe (field: Field) (writer: byte IBufferWriter) =
        writer.Write(Encoding.ASCII.GetBytes field.Name)
        writer.Write(Tokens.FieldColon.Span)
        writer.Write(Encoding.UTF8.GetBytes field.Value)
        writer.Write(Tokens.LineBreak.Span)

    /// Encode an HTTP field list into a buffer writer without flushing.
    let inline encodeListToPipe (fields: Field List) (writer: byte IBufferWriter) =
        for field in fields do
            encodeToPipe field writer
