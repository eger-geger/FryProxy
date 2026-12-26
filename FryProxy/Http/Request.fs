namespace FryProxy.Http

open System
open System.Buffers
open System.IO.Pipelines
open System.Net.Http
open FryProxy.Extension
open FryProxy.Http.Fields
open FryProxy.IO

[<Struct>]
type RequestHeader = { RequestLine: RequestLine; Fields: Field list }

[<Struct>]
type RequestMessage = { Header: RequestHeader; Body: MessageBody }

[<RequireQualifiedAccess>]
module Request =

    /// Replace or add a header field in/to a request message.
    let withField (fld: Field) (msg: RequestMessage) =
        { msg with Header.Fields = Message.replaceField fld msg.Header.Fields }

    /// Replace or add a model-defined field in/to a request message.
    let withFieldOf (fld: #IFieldModel<_>) = withField (FieldOf fld)

    /// Removes all header fields with a name from a request message.
    let withoutField name (msg: RequestMessage) =
        { msg with Header.Fields = Message.removeField name msg.Header.Fields }

    /// Encode a request line, fields, and terminating empty line to a buffer writer without flushing it.
    let encodeHeaderToPipe (header: RequestHeader) (writer: byte IBufferWriter) =
        RequestLine.encodeToPipe header.RequestLine writer
        Field.encodeListToPipe header.Fields writer
        do writer.Advance <| Tokens.encodeLineBreak (writer.GetSpan(2)) 0

    /// Encode a complete request message to a pipe writer, flushing the header before encoding the body.
    /// Returns the final flush result and does not complete the writer.
    let inline encodeToPipeAsync (message: RequestMessage) =
        pipeWriter {
            do! encodeHeaderToPipe message.Header
            do! WriterTask.flush
            return! Message.encodeBodyToPipeAsync message.Body
        }

    /// Serialize a request header to memory.
    let serializeHeader (header: RequestHeader) =
        let writer = ArrayBufferWriter<byte>()
        encodeHeaderToPipe header writer
        writer.WrittenSpan.ToArray()

    /// Attempt to split authority into host and port, using the given default port if one is omitted.
    /// Returns None for malformed authority.
    let trySplitAuthority (authority: string) =
        match authority.Split(':') with
        | [| host |] -> ValueSome(host, ValueNone)
        | [| host; port |] ->
            match Int32.TryParse(port) with
            | true, p -> ValueSome(host, ValueSome(p))
            | _ -> ValueNone
        | _ -> ValueNone

    /// Resolve requested resource identifier based on information from first line and headers.
    let tryResolveTarget { RequestLine = { Method = method; Target = target }; Fields = fields } : Target voption =
        let hostField =
            lazy
                fields
                |> Host.TryFind
                |> Option.map (_.Host)
                |> Option.toValue
                |> ValueOption.bind (trySplitAuthority)
                |> ValueOption.map ((<||) Target.create)

        if method = HttpMethod.Connect then
            trySplitAuthority (target) |> ValueOption.map ((<||) Target.create)
        elif method = HttpMethod.Options && target = "*" then
            hostField.Value
        else
            match Uri.tryParse target with
            | ValueSome url when url.IsAbsoluteUri ->
                { Host = url.Host
                  Port = if url.IsDefaultPort then ValueNone else ValueSome(url.Port) }
                |> ValueSome
            | ValueSome _ -> hostField.Value
            | ValueNone -> ValueNone
