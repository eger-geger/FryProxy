namespace FryProxy.Http

open System
open System.Buffers
open System.Buffers.Text
open System.IO.Pipelines
open System.Text

[<Struct>]
type ChunkHeader = { Size: uint64; Extensions: string list }

[<RequireQualifiedAccess>]
module ChunkHeader =

    let create size extensions =
        { Size = size; Extensions = extensions }

    /// Convert chunk size and extensions to string.
    let encode { Size = size; Extensions = ext } : string = String.Join(';', $"{size:X}" :: ext)

    let inline private binarySize (header: ChunkHeader) =
        header.Extensions
        |> List.fold
            (fun acc ext ->
                let size = Encoding.UTF8.GetByteCount ext

                if size > Int32.MaxValue - acc - 1 then
                    invalidArg (nameof header) "Encoded chunk header is too large."
                else
                    acc + size + 1)
            18

    /// Encode chunk size and extensions into the pipe writer, followed by a line break.
    let encodeToPipe (header: ChunkHeader) (pw: PipeWriter) =
        let span = pw.GetSpan(binarySize header)
        let mutable offset = 0

        let _ = Utf8Formatter.TryFormat(header.Size, span, &offset, StandardFormat('X'))

        for extension in header.Extensions do
            span[offset] <- ';'B
            offset <- offset + 1
            offset <- offset + Encoding.UTF8.GetBytes(extension, span.Slice(offset))

        span[offset] <- '\r'B
        span[offset + 1] <- '\n'B
        offset <- offset + 2

        pw.Advance(offset)

    /// Reads through the next `;`, trimming BWS on both sides of that delimiter as allowed by RFC 9112 Section 7.1.1.
    /// If no delimiter remains, returns and consumes the complete remaining sequence without trimming it.
    let inline private tryReadToDelimiter (result: byte ReadOnlySequence outref, reader: byte SequenceReader byref) =
        let found = reader.TryReadTo(&result, ';'B, advancePastDelimiter = true)

        if not found then
            result <- reader.UnreadSequence
            reader.Advance(reader.Remaining)
        else
            result <- Tokens.trimSuffix (fun b -> b = ' 'B || b = '\t'B) result
            do ignore <| reader.AdvancePastAny(Tokens.SpaceBytes.Span)

        found

    /// Decodes a `chunk-size` (`1*HEXDIG`) as defined by RFC 9112 Section 7.1.1.
    /// Returns `ValueNone` for an empty sequence, non-hexadecimal bytes, or a value exceeding `uint64`.
    let inline tryDecodeSize (bytes: byte ReadOnlySequence) =
        let mutable reader = SequenceReader(bytes)
        let mutable size = 0UL
        let mutable next = 0uy
        let mutable valid = true

        while valid && reader.TryRead(&next) do
            match Tokens.tryParseHexDigit next with
            | ValueSome n ->
                let num64 = uint64 n
                let bound = (UInt64.MaxValue - num64) >>> 4

                if size > bound then
                    valid <- false
                else
                    size <- (size <<< 4) + num64
            | ValueNone -> valid <- false

        if valid && reader.Consumed > 0 then
            ValueSome size
        else
            ValueNone

    /// Advances past a `token` (`1*tchar`) as defined by RFC 9110 Section 5.6.2.
    /// Returns false if the reader is not positioned at a token character.
    let private tryAdvancePastToken (reader: byte SequenceReader byref) =
        let start = reader.Consumed
        let mutable char = 0uy

        while reader.TryPeek(&char) && Tokens.isTokenChar char do
            reader.Advance(1L)

        reader.Consumed > start

    /// Returns whether a byte is valid after a backslash in a `quoted-pair`, per RFC 9110 Section 5.6.4.
    let inline private isQuotedPair (value: byte) =
        value = '\t'B
        || value = ' 'B
        || (value >= '!'B && value <= '~'B)
        || value >= 0x80uy

    /// Returns whether a byte is valid as `qdtext` inside a `quoted-string`, per RFC 9110 Section 5.6.4.
    let inline private isQuotedText (value: byte) =
        value <> '"'B && value <> '\\'B && isQuotedPair value

    /// Advances past a complete `quoted-string` (`DQUOTE *( qdtext / quoted-pair ) DQUOTE`), per RFC 9110 Section 5.6.4.
    /// Returns false for a missing opening or closing quote or invalid quoted content.
    let private tryAdvancePastQuotedString (reader: byte SequenceReader byref) =
        let mutable byte = 0uy
        let start = reader.Consumed

        if not (reader.TryRead(&byte) && byte = '"'B) then
            do reader.Rewind(1L)
            false
        else
            let mutable valid = true
            let mutable closed = false

            while valid && not closed && reader.TryRead(&byte) do
                if byte = '"'B then
                    closed <- true
                elif byte = '\\'B then
                    valid <- reader.TryRead(&byte) && isQuotedPair byte
                else
                    valid <- isQuotedText byte

            if not valid then
                do reader.Rewind(reader.Consumed - start)

            valid && closed

    /// Consumes the optional `BWS` around an `=` in the chunk-extension grammar (RFC 9112 Section 7.1.1).
    /// Returns false and restores the reader position when no assignment delimiter is present.
    let inline tryAdvancePastAssignment (reader: byte SequenceReader byref) : bool =
        let mutable byte = 0uy
        let start = reader.Consumed

        do ignore <| reader.AdvancePastAny(Tokens.SpaceBytes.Span)

        let found = reader.TryRead(&byte) && byte = '='B

        if found then
            do ignore <| reader.AdvancePastAny(Tokens.SpaceBytes.Span)
        else
            do reader.Rewind(reader.Consumed - start)

        found

    /// Parses the optional `[ BWS "=" BWS chunk-ext-val ]` portion, where the value is a `token` or `quoted-string`.
    /// The grammar is defined by RFC 9112 Section 7.1.1; absent assignment is valid, but an empty or malformed value is not.
    let inline private tryAdvancePastExtensionValue (reader: byte SequenceReader byref) : bool =
        not (tryAdvancePastAssignment &reader)
        || tryAdvancePastQuotedString &reader
        || tryAdvancePastToken &reader

    /// Reads one `chunk-ext-name` and its optional value from the reader, as defined by RFC 9112 Section 7.1.1.
    /// Returns the owned extension text without its leading semicolon, retaining `=` and quote marks when present.
    let private tryReadExtension (reader: byte SequenceReader byref) =
        let start = reader.Position

        if not <| tryAdvancePastToken &reader then
            ValueNone
        elif not <| tryAdvancePastExtensionValue &reader then
            ValueNone
        else
            let ext = reader.Sequence.Slice(start, reader.Position)
            ValueSome <| String.Create(int ext.Length, ext, Tokens.copyCharsTo)

    /// Parses the extension tail after its first semicolon and following BWS have been consumed.
    /// Implements RFC 9112 Section 7.1.1 `chunk-ext`, requiring each extension name and value to match its grammar.
    let private tryParseExtensionList (bytes: byte ReadOnlySequence) =
        let mutable reader = SequenceReader bytes
        let mutable extensions = ResizeArray<string>()
        let mutable valid = true
        let mutable reading = true

        while valid && reading do
            match tryReadExtension &reader with
            | ValueNone -> valid <- false
            | ValueSome ext ->
                let mutable trailing = ReadOnlySequence.Empty
                let hasMore = tryReadToDelimiter (&trailing, &reader)

                if trailing.IsEmpty then
                    extensions.Add(ext)
                    reading <- hasMore
                else
                    valid <- false

        if valid then
            ValueSome <| List.ofSeq extensions
        else
            ValueNone

    /// Parses a terminated chunk header using the chunk-size and chunk-extension grammar in RFC 9112 Section 7.1.1.
    /// Accepts LF or CRLF and returns `ValueNone` for malformed syntax, overflow, or trailing bytes.
    let tryParse (bytes: byte ReadOnlySequence) : ChunkHeader ValueOption =
        let mutable reader = SequenceReader(bytes)
        let mutable line = ReadOnlySequence.Empty

        if not <| Tokens.tryReadToLineBreak (&line, &reader) then
            ValueNone
        elif not reader.End then
            ValueNone
        else
            let mutable lineReader = SequenceReader(line)
            let mutable sizeBytes = ReadOnlySequence.Empty

            let hasExtensions = tryReadToDelimiter (&sizeBytes, &lineReader)

            match tryDecodeSize sizeBytes with
            | ValueNone -> ValueNone
            | ValueSome size when hasExtensions ->
                line.Slice(lineReader.Position)
                |> tryParseExtensionList
                |> ValueOption.map (create size)
            | ValueSome size -> ValueSome { Size = size; Extensions = [] }


type ChunkHeader with

    member header.Encode() = ChunkHeader.encode header
