namespace FryProxy.Http

open System
open System.Buffers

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
