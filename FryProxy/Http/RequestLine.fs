namespace FryProxy.Http

open System
open System.Buffers
open System.Net.Http


[<Struct>]
type RequestLine =
    { Method: HttpMethod
      Target: string
      Version: Version }

    interface StartLine with

        member this.Version = this.Version

        member this.Encode() =
            $"{this.Method} {this.Target} HTTP/{this.Version}"

[<RequireQualifiedAccess>]
module RequestLine =

    /// Curried factory for RequestLine.
    let create version method uri =
        { Target = if isNull uri then nullArg (nameof uri) else uri
          Method = method
          Version = if isNull version then nullArg (nameof version) else version }

    /// Create HTTP/1.1 request line
    let create11: HttpMethod -> String -> RequestLine = create (Version(1, 1))

    /// Parses an LF- or CRLF-terminated HTTP/1 request-line, accepting any number of SP or HTAB bytes between fields.
    /// Returns `ValueNone` unless its method, request-target, HTTP-version, and line ending are valid.
    let tryParse (seq: byte ReadOnlySequence) : RequestLine ValueOption =
        let mutable reader = SequenceReader(seq)
        let mutable method = ReadOnlySequence.Empty
        let mutable target = ReadOnlySequence.Empty
        let mutable versionBytes = ReadOnlySequence.Empty

        if not <| Tokens.tryReadToWhitespace (&method, &reader) then
            ValueNone
        elif not <| Tokens.tryReadToWhitespace (&target, &reader) then
            ValueNone
        elif not <| Tokens.tryReadToLineBreak (&versionBytes, &reader) then
            ValueNone
        elif not reader.End then
            ValueNone
        else
            match Method.tryParse method with
            | ValueNone -> ValueNone
            | ValueSome method ->
                match Protocol.tryParse versionBytes with
                | ValueNone -> ValueNone
                | ValueSome version ->
                    match RequestTarget.tryParse method target with
                    | Ok target -> ValueSome { Method = method; Version = version; Target = target }
                    | Error _ -> ValueNone
