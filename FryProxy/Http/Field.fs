namespace FryProxy.Http

open System
open System.Buffers
open System.IO.Pipelines
open Microsoft.FSharp.Core
open System.Text

[<Struct>]
type Field = { Name: string; Value: string }

[<RequireQualifiedAccess>]
module Field =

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

    /// Attempt to decode a UTF-8 encoded line as a folded continuation of a field value.
    let tryFoldedLine (line: byte ReadOnlySequence) =
        let mutable reader = SequenceReader(line)
        let mutable first = 0uy

        if reader.TryRead(&first) && (first = ' 'B || first = '\t'B) then
            Some(Encoding.UTF8.GetString(&line).Trim())
        else
            None

    /// Split a UTF-8 encoded field line at its first colon, trimming both parts.
    /// Returns None when the colon is missing or the trimmed field name is empty.
    let trySplitNameValue (line: byte ReadOnlySequence) =
        let mutable reader = SequenceReader(line)
        let mutable name = ReadOnlySequence.Empty

        if not (reader.TryReadTo(&name, ':'B)) then
            None
        else
            let valueBytes = reader.UnreadSequence
            let name = Encoding.UTF8.GetString(&name).Trim()

            if String.IsNullOrWhiteSpace name then
                None
            else
                Some(name, Encoding.UTF8.GetString(&valueBytes).Trim())

    /// Encode HTTP field for transmission.
    let inline encode { Name = name; Value = value } = $"{name}: {value}"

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

    /// Encode an HTTP field and its line break into the pipe writer buffer without flushing.
    let inline encodeToPipe (field: Field) (pw: PipeWriter) =
        let nameSize = Encoding.UTF8.GetByteCount field.Name
        let valueSize = Encoding.UTF8.GetByteCount field.Value

        if valueSize > Int32.MaxValue - nameSize - 4 then
            invalidArg (nameof field) "Encoded field is too large."

        let span = pw.GetSpan(nameSize + valueSize + 4)
        let mutable offset = Encoding.UTF8.GetBytes(field.Name, span)

        span[offset] <- ':'B
        span[offset + 1] <- ' 'B
        offset <- offset + 2
        offset <- offset + Encoding.UTF8.GetBytes(field.Value, span.Slice(offset))
        span[offset] <- '\r'B
        span[offset + 1] <- '\n'B

        pw.Advance(offset + 2)
    
    /// Encode an HTTP field list into the pipe writer buffer without flushing.
    let inline encodeListToPipe (fields: Field List) pw =
        for field in fields do
            encodeToPipe field pw

type Field with

    member field.Encode() = Field.encode field
