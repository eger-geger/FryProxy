namespace FryProxy.Http

open System.Buffers
open System.Net
open System.Text
open FryProxy.Http.Fields
open FryProxy.IO

[<Struct>]
type ResponseMessageHead = { StatusLine: StatusLine; Fields: Field list }

[<Struct>]
type ResponseMessage = { ResponseHead: ResponseMessageHead; Body: MessageBody }

[<RequireQualifiedAccess>]
module Response =

    /// Replace or add a header field in/to a response message.
    let withField (fld: Field) (msg: ResponseMessage) =
        { msg with
            ResponseHead.Fields = Message.replaceField fld msg.ResponseHead.Fields }

    /// Replace or add a model-defined field in/to a response message.
    let withFieldOf (fld: #IFieldModel<_>) = withField (FieldOf fld)

    /// Removes all header fields with a name from a response message.
    let withoutField name (msg: ResponseMessage) =
        { msg with
            ResponseHead.Fields = Message.removeField name msg.ResponseHead.Fields }

    /// Encode a status line, fields, and terminating empty line to a buffer writer without flushing it.
    let encodeHeaderToPipe (header: ResponseMessageHead) (writer: byte IBufferWriter) =
        StatusLine.encodeToPipe header.StatusLine writer
        Field.encodeListToPipe header.Fields writer
        do writer.Advance <| Tokens.encodeLineBreak (writer.GetSpan(2)) 0

    /// Encode a complete response message to a pipe writer, flushing the header before encoding the body.
    /// Returns the final flush result and does not complete the writer.
    let inline encodeToPipeAsync (message: ResponseMessage) =
        pipeWriter {
            do! encodeHeaderToPipe message.ResponseHead
            do! WriterTask.flush
            return! Message.encodeBodyToPipeAsync message.Body
        }

    let empty code : ResponseMessage =
        { ResponseHead = { StatusLine = StatusLine.createDefault code; Fields = [] }
          Body = Empty }

    let emptyStatus (status: HttpStatusCode) = empty (uint16 status)

    let emptyConnectionClose (status: HttpStatusCode) =
        { ResponseHead =
            { StatusLine = StatusLine.createDefault (uint16 status)
              Fields = [ Connection.CloseField ] }
          Body = Empty }

    let plainText code (body: string) : ResponseMessage =
        let bytes = Encoding.UTF8.GetBytes(body)

        { ResponseHead =
            { StatusLine = StatusLine.createDefault code
              Fields =
                [ FieldOf(ContentType.TextPlain Encoding.UTF8)
                  FieldOf { ContentLength = uint64 bytes.LongLength } ] }
          Body = Sized(MemoryByteSource bytes) }

    let trace (req: RequestMessage) =
        let body = Request.serializeHeader req.RequestHead

        { ResponseHead =
            { StatusLine =
                { Code = 200us
                  Version = req.RequestHead.RequestLine.Version
                  Reason = ReasonPhrase.forStatusCode 200us }
              Fields =
                [ FieldOf ContentType.MessageHttp
                  FieldOf { ContentLength = uint64 body.Length } ] }
          Body = Sized(MemoryByteSource(body)) }
