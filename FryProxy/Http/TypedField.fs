namespace FryProxy.Http

#nowarn FS3391

open System
open System.Buffers
open System.Net
open System.Text

/// Identifies a field name represented by a shared canonical name in the typed-field table.
type FieldType =
    | Host = 0uy
    | ContentLength = 1uy
    | Accept = 2uy
    | AcceptEncoding = 3uy
    | AcceptLanguage = 4uy
    | Authorization = 5uy
    | CacheControl = 6uy
    | Connection = 7uy
    | ContentEncoding = 8uy
    | ContentType = 9uy
    | Cookie = 10uy
    | Date = 11uy
    | ETag = 12uy
    | Expect = 13uy
    | IfModifiedSince = 14uy
    | IfNoneMatch = 15uy
    | LastModified = 16uy
    | Location = 17uy
    | MaxForwards = 18uy
    | Range = 19uy
    | Referer = 20uy
    | Server = 21uy
    | SetCookie = 22uy
    | TransferEncoding = 23uy
    | UserAgent = 24uy
    | Via = 25uy

/// Indicates whether a field uses a shared known name or carries its own name memory.
[<Struct>]
type FieldKind =
    /// The field name is not represented by a `FieldType` entry.
    | Generic
    /// The field name is represented by the specified shared `FieldType` entry.
    | Typed of FieldType

/// Zero heap representation of an HTTP field. Allow using shared memory for common field names and values.
[<Struct; CustomEquality; NoComparison>]
type TypedField =
    {
        /// Indicates whether the name is shared through a known `FieldType` or stored as a generic name.
        Kind: FieldKind
        /// The field name bytes. Typed fields normally refer to their canonical name in `Names`.
        Name: byte ReadOnlyMemory
        /// The field value bytes.
        Value: byte ReadOnlyMemory
    }

    /// Decodes the field name as ASCII.
    member field.NameString = Encoding.ASCII.GetString field.Name.Span

    /// Decodes the field value as UTF-8. Use `Value` when byte-preserving access is required.
    member field.ValueString = Encoding.UTF8.GetString field.Value.Span

    /// Gets the number of field-name and field-value bytes stored for this field.
    member field.RentedSize =
        match field.Kind with
        | Generic -> field.Name.Length + field.Value.Length
        | Typed _ -> field.Value.Length

    /// Encodes this HTTP field and its CRLF terminator into a buffer writer without flushing.
    member inline field.EncodeTo(wr: byte IBufferWriter) =
        wr.Write(field.Name.Span)
        wr.Write(Tokens.FieldColon.Span)
        wr.Write(field.Value.Span)
        wr.Write(Tokens.LineBreak.Span)

    interface IEquatable<TypedField> with
        member field.Equals(other: TypedField) =
            field.Kind = other.Kind
            && field.Name.Span.SequenceEqual(other.Name.Span)
            && field.Value.Span.SequenceEqual(other.Value.Span)

    override field.Equals(obj) =
        match obj with
        | :? TypedField as other -> (field :> TypedField IEquatable).Equals(other)
        | _ -> false

    override field.GetHashCode() =
        let mutable hash = HashCode()
        hash.Add(field.Kind)

        match field.Kind with
        | Generic ->
            for i in 0 .. field.Name.Span.Length - 1 do
                hash.Add(field.Name.Span[i])
        | Typed t -> hash.Add(t)

        for i in 0 .. field.Value.Length - 1 do
            hash.Add(field.Value.Span[i])

        hash.ToHashCode()

    /// Formats the field as `name: value`, decoding its name as ASCII and value as UTF-8.
    override field.ToString() =
        $"{field.NameString}: {field.ValueString}"

module TypedField =

    /// Canonical byte names indexed by `FieldType` numeric value; internal so callers cannot mutate the table.
    let internal Names =
        [| ReadOnlyMemory "Host"B
           ReadOnlyMemory "Content-Length"B
           ReadOnlyMemory "Accept"B
           ReadOnlyMemory "Accept-Encoding"B
           ReadOnlyMemory "Accept-Language"B
           ReadOnlyMemory "Authorization"B
           ReadOnlyMemory "Cache-Control"B
           ReadOnlyMemory "Connection"B
           ReadOnlyMemory "Content-Encoding"B
           ReadOnlyMemory "Content-Type"B
           ReadOnlyMemory "Cookie"B
           ReadOnlyMemory "Date"B
           ReadOnlyMemory "ETag"B
           ReadOnlyMemory "Expect"B
           ReadOnlyMemory "If-Modified-Since"B
           ReadOnlyMemory "If-None-Match"B
           ReadOnlyMemory "Last-Modified"B
           ReadOnlyMemory "Location"B
           ReadOnlyMemory "Max-Forwards"B
           ReadOnlyMemory "Range"B
           ReadOnlyMemory "Referer"B
           ReadOnlyMemory "Server"B
           ReadOnlyMemory "Set-Cookie"B
           ReadOnlyMemory "Transfer-Encoding"B
           ReadOnlyMemory "User-Agent"B
           ReadOnlyMemory "Via"B |]

    /// Gets the canonical name memory for a known field type.
    let typedName (fieldType: FieldType) = Names[int fieldType]

    /// Creates a field with its own name and value memories; the supplied memories are retained without copying.
    let inline generic name value =
        { Kind = Generic; Name = name; Value = value }

    /// Creates a field using the shared canonical name for `fieldType` and the supplied value memory.
    let typed fieldType value =
        { Kind = Typed fieldType; Value = value; Name = Names[int fieldType] }

    /// Returns whether a byte is SP or HTAB.
    let inline isSpace (value: byte) = value = ' 'B || value = '\t'B

    /// Returns whether a byte is allowed in an HTTP field value: HTAB, SP, visible ASCII, or obs-text (RFC 9110 Section 5.5).
    let inline private isValueChar (value: byte) =
        isSpace value || (value >= 0x20uy && value <> 0x7Fuy)

    let inline private tryReadFieldValue (value: byte ReadOnlySequence outref) (reader: byte SequenceReader byref) =
        do ignore <| reader.AdvancePastAny Tokens.SpaceBytes.Span
        value <- Tokens.trimSuffixWhile isSpace reader.UnreadSequence
        Tokens.matchAll isValueChar value

    let inline private tryReadFieldName (name: byte ReadOnlySequence outref) (reader: byte SequenceReader byref) =
        reader.TryReadTo(&name, ':'B) && Tokens.isTokenSequence name && not name.IsEmpty

    /// Copies a sequence into the beginning of `mem` and returns the memory slice containing the copied bytes.
    /// The destination must be at least as large as the sequence.
    let inline copyToMemory (mem: byte Memory) (seq: byte ReadOnlySequence) : byte Memory =
        let staging = mem.Slice(0, int seq.Length)
        seq.CopyTo(staging.Span)
        staging

    /// Finds a known field name case-insensitively, returning its canonical name memory;
    /// otherwise returns `Generic` with the supplied name memory.
    let detectFieldKind (name: byte Memory) : struct (FieldKind * byte ReadOnlyMemory) =
        match Array.FindIndex(Names, (fun typed -> Ascii.EqualsIgnoreCase(typed.Span, name.Span))) with
        | -1 -> Generic, name
        | index -> Typed(LanguagePrimitives.EnumOfValue(byte index)), Names[index]

    /// Parses an HTTP field line, optionally terminated by LF or CRLF, into a typed field while reusing canonical names.
    /// Returns `BadRequest` for invalid syntax or `RequestHeaderFieldsTooLarge` when the supplied memory is insufficient.
    let tryParseInto (mem: byte Memory) (seq: byte ReadOnlySequence) : Result<TypedField, HttpStatusCode> =
        let mutable reader = SequenceReader(Tokens.trimLineBreak seq)
        let mutable nameSlice = ReadOnlySequence.Empty
        let mutable valueSlice = ReadOnlySequence.Empty

        if not (tryReadFieldName &nameSlice &reader && tryReadFieldValue &valueSlice &reader) then
            Error HttpStatusCode.BadRequest
        elif int64 mem.Length < nameSlice.Length + valueSlice.Length then
            Error HttpStatusCode.RequestHeaderFieldsTooLarge
        else
            match detectFieldKind (copyToMemory mem nameSlice) with
            | Generic, name ->
                let value = copyToMemory (mem.Slice(name.Length)) valueSlice
                Ok { Kind = Generic; Name = name; Value = value }
            | Typed _ as kind, name ->
                let value = copyToMemory mem valueSlice
                Ok { Kind = kind; Name = name; Value = value }

    /// Validates and copies a folded field-value continuation into the destination memory.
    /// Returns the number of copied bytes (excluding a terminal line break), or zero when the input is not a continuation.
    /// Returns `BadRequest` for invalid field-value bytes and `RequestHeaderFieldsTooLarge` when the destination is too small.
    let tryParseFoldedValueInto (mem: byte Memory) (seq: byte ReadOnlySequence) : Result<int, HttpStatusCode> =
        let value = Tokens.trimLineBreak seq

        if value.IsEmpty || not (isSpace value.FirstSpan[0]) then
            Ok 0
        elif not (Tokens.matchAll isValueChar value) then
            Error HttpStatusCode.BadRequest
        elif int64 mem.Length < value.Length then
            Error HttpStatusCode.RequestHeaderFieldsTooLarge
        else
            do value.CopyTo mem.Span
            Ok(int value.Length)
