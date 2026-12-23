namespace FryProxy.Http

open System
open System.Buffers
open System.IO.Pipelines
open System.Net.Http
open System.Text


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

    /// Encode a request line and its CRLF terminator into the pipe writer without flushing.
    let encodeToPipe (line: RequestLine) (pw: PipeWriter) =
        let methodSize = Encoding.UTF8.GetByteCount line.Method.Method
        let targetSize = Encoding.UTF8.GetByteCount line.Target
        
        let size =
            4L // Space and line break
            + int64 methodSize
            + int64 targetSize
            + int64 Protocol.binaryVersionSize

        if size > int64 Int32.MaxValue then
            invalidArg (nameof line) "Encoded request line is too large."

        let span = pw.GetSpan(int size)
        let mutable offset = Encoding.UTF8.GetBytes(line.Method.Method, span)
        offset <- Tokens.encodeSpace span offset

        offset <- offset + Encoding.UTF8.GetBytes(line.Target, span.Slice(offset))
        offset <- Tokens.encodeSpace span offset

        offset <- offset + Protocol.encodeVersion line.Version (span.Slice(offset))
        offset <- Tokens.encodeLineBreak span offset

        pw.Advance(offset)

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
