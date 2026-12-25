module FryProxy.Http.TypedField

#nowarn FS3391

open System
open System.Buffers
open System.Text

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

[<Struct>]
type FieldKind =
    | Generic
    | Typed of FieldType

[<Struct; CustomEquality; NoComparison>]
type TypedField =
    { Kind: FieldKind
      Name: byte ReadOnlyMemory
      Value: byte ReadOnlyMemory }

    member field.NameString = Encoding.ASCII.GetString field.Name.Span

    member field.ValueString = Encoding.UTF8.GetString field.Value.Span

    member field.UniqueSize =
        match field.Kind with
        | Generic -> field.Name.Length + field.Value.Length
        | Typed _ -> field.Value.Length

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

    override field.ToString() =
        $"{field.NameString}: {field.ValueString}"

module TypedField =

    let Names =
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


    let inline typedName (fieldType: FieldType) = Names[int fieldType]

    let inline createGeneric name value =
        { Kind = Generic; Name = name; Value = value }

    let inline createTyped fieldType value =
        { Kind = Typed fieldType; Value = value; Name = Names[int fieldType] }

    let inline isSpace (value: byte) = value = ' 'B || value = '\t'B

    /// Returns whether a byte is allowed in an HTTP field value: HTAB, SP, visible ASCII, or obs-text (RFC 9110 Section 5.5).
    let inline private isValueChar (value: byte) =
        isSpace value || (value >= 0x20uy && value <> 0x7Fuy)

    let inline private tryReadFieldValue (value: byte ReadOnlySequence outref) (reader: byte SequenceReader byref) =
        do ignore <| reader.AdvancePastAny Tokens.SpaceBytes.Span
        value <- Tokens.trimSuffix isSpace reader.UnreadSequence
        Tokens.matchAll isValueChar value

    let inline private tryReadFieldName (name: byte ReadOnlySequence outref) (reader: byte SequenceReader byref) =
        reader.TryReadTo(&name, ':'B) && Tokens.isTokenSequence name && not name.IsEmpty

    let inline copyToMemory (mem: byte Memory) (seq: byte ReadOnlySequence) : byte Memory =
        let staging = mem.Slice(0, int seq.Length)
        seq.CopyTo(staging.Span)
        staging

    let detectFieldKind (name: byte Memory) : struct (FieldKind * byte ReadOnlyMemory) =
        match Array.FindIndex(Names, (fun typed -> Ascii.EqualsIgnoreCase(typed.Span, name.Span))) with
        | -1 -> Generic, name
        | index -> Typed(LanguagePrimitives.EnumOfValue(byte index)), Names[index]

    let tryParseInto (mem: byte Memory) (line: byte ReadOnlySequence) : TypedField ValueOption =
        let mutable reader = SequenceReader(line)
        let mutable nameSlice = ReadOnlySequence.Empty
        let mutable valueSlice = ReadOnlySequence.Empty

        if not (tryReadFieldName &nameSlice &reader && tryReadFieldValue &valueSlice &reader) then
            ValueNone
        elif int64 mem.Length < nameSlice.Length + valueSlice.Length then
            invalidArg (nameof mem) "Insufficient destination size"
        else
            match detectFieldKind (copyToMemory mem nameSlice) with
            | Generic, name ->
                let value = copyToMemory (mem.Slice(name.Length)) valueSlice
                ValueSome { Kind = Generic; Name = name; Value = value }
            | Typed _ as kind, name ->
                let value = copyToMemory mem valueSlice
                ValueSome { Kind = kind; Name = name; Value = value }
