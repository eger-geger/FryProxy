namespace FryProxy.Http

open System
open System.Buffers
open System.IO.Pipelines
open System.Text

[<Struct>]
type StatusLine =
    { Version: Version
      Code: uint16
      Reason: string }

    interface StartLine with
        member this.Version = this.Version

        member this.Encode() =
            $"HTTP/{this.Version} {this.Code} {this.Reason}"

[<RequireQualifiedAccess>]
module StatusLine =

    let inline private encodeStatusCode (code: uint16) (span: byte Span) offset =
        let code = int code
        span[offset] <- '0'B + byte (code / 100)
        span[offset + 1] <- '0'B + byte (code / 10 % 10)
        span[offset + 2] <- '0'B + byte (code % 10)
        offset + 3

    /// Encode a status line and its CRLF terminator into the pipe writer without flushing.
    let encodeToPipe (line: StatusLine) (pw: PipeWriter) =
        if line.Code < 100us || line.Code > 999us then
            invalidArg (nameof line) "Status code must be a three-digit value."

        let size =
            7L // status code + space + line break
            + int64 (Encoding.UTF8.GetByteCount line.Reason)
            + int64 Protocol.binaryVersionSize

        if size > int64 Int32.MaxValue then
            invalidArg (nameof line) "Encoded status line is too large."

        let span = pw.GetSpan(int size)
        let mutable offset = Protocol.encodeVersion line.Version span
        offset <- Tokens.encodeSpace span offset

        offset <- encodeStatusCode line.Code span offset
        offset <- Tokens.encodeSpace span offset

        offset <- offset + Encoding.UTF8.GetBytes(line.Reason, span.Slice(offset))
        offset <- Tokens.encodeLineBreak span offset

        pw.Advance(offset)

    /// Maximum number of bytes accepted by `tryParse`, including the LF and optional preceding CR.
    [<Literal>]
    let MaxSize = 1024

    let create version code reason =
        if isNull version then
            nullArg (nameof version)

        { Version = version; Code = code; Reason = reason }

    let createDefault code =
        create (Version(1, 1)) code (ReasonPhrase.forStatusCode code)

    /// Decodes a three-digit `status-code` as defined by RFC 9112 Section 4.1.
    /// Returns `ValueNone` when the sequence does not contain exactly three decimal digits.
    let tryDecodeStatusCode (seq: byte ReadOnlySequence) : uint16 ValueOption =
        if seq.Length <> 3L then
            ValueNone
        else
            let mutable reader = SequenceReader(seq)
            let mutable first = 0uy
            let mutable second = 0uy
            let mutable third = 0uy

            if reader.TryRead(&first) && reader.TryRead(&second) && reader.TryRead(&third) then
                ValueOption.map3
                    (fun a b c -> uint16 a * 100us + uint16 b * 10us + uint16 c)
                    (Tokens.parseDigit first)
                    (Tokens.parseDigit second)
                    (Tokens.parseDigit third)
            else
                ValueNone

    /// Parses an LF- or CRLF-terminated HTTP status-line, rejecting trailing bytes, invalid fields,
    /// and inputs longer than `MaxSize` bytes.
    let tryParse (seq: byte ReadOnlySequence) : StatusLine ValueOption =
        let mutable reader = SequenceReader(seq)
        let mutable versionBytes = ReadOnlySequence.Empty
        let mutable statusBytes = ReadOnlySequence.Empty
        let mutable reasonBytes = ReadOnlySequence.Empty

        if seq.Length > int64 MaxSize then
            ValueNone
        elif not <| Tokens.tryReadToWhitespace (&versionBytes, &reader) then
            ValueNone
        elif not <| Tokens.tryReadToWhitespace (&statusBytes, &reader) then
            ValueNone
        elif not <| Tokens.tryReadToLineBreak (&reasonBytes, &reader) then
            ValueNone
        elif not reader.End then
            ValueNone
        else
            match Protocol.tryParse versionBytes with
            | ValueNone -> ValueNone
            | ValueSome version ->
                match tryDecodeStatusCode statusBytes with
                | ValueNone -> ValueNone
                | ValueSome status ->
                    match ReasonPhrase.tryDecode reasonBytes with
                    | ValueNone -> ValueNone
                    | ValueSome reason -> ValueSome { Version = version; Code = status; Reason = reason }
