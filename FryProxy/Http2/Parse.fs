module FryProxy.Http2.Parse

open System
open System.Buffers
open FryProxy.IO.BufferedParser
open FryProxy.Http2
open FryProxy.Http2.Frames

type FrameSizeError(message: string) =
    inherit ParseError(message)
    new() = FrameSizeError("HTTP/2 frame size exceeds maximum allowed size")

let private preface = "PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n"B

let private startsWith (prefix: byte ReadOnlySpan) (buff: byte ReadOnlySequence) =
    let reader = SequenceReader(buff) in reader.IsNext prefix

let httpVersion: Parser<struct (uint8 * uint8)> =
    Parser.peekExactly 7u (fun buff ->
        let reader = SequenceReader(buff)

        if reader.IsNext "PRI"B then
            struct (2uy, 0uy) //TODO: better version representation
        elif
            reader.IsNext "GET"B
            || reader.IsNext "POST"B
            || reader.IsNext "HEAD"B
            || reader.IsNext "PUT"B
            || reader.IsNext "DELETE"B
            || reader.IsNext "CONNECT"B
            || reader.IsNext "OPTIONS"B
            || reader.IsNext "TRACE"B
            || reader.IsNext "PATCH"B
        then
            struct (1uy, 1uy)
        else
            struct (0uy, 0uy))
    |> Parser.bind (function
        | struct (0uy, 0uy) -> Parser.failed "Unknown HTTP method"
        | version -> Parser.unit version)

let connectionPreface: Parser<bool> =
    Parser.peekExactly (uint32 preface.Length) (fun buff ->
        startsWith (ReadOnlySpan.op_Implicit preface) buff)
    |> Parser.bind (fun matches ->
        if matches then
            Parser.discard (uint64 preface.Length) |> Parser.map (fun () -> true)
        else
            Parser.unit false)
    |> Parser.commit

let frameHeader: Parser<FrameHeader> =
    Parser.decodeExactly 9u (fun buff -> FrameHeader.decode (buff.ToArray().AsSpan()))

let inline paddingAndBodySize (fh: FrameHeader) : (struct (byte * uint)) Parser =
    let padded = FrameHeader.hasFlag FrameFlags.PADDED fh

    if padded && fh.Length < 1u then
        raise (FrameSizeError $"Frame length {fh.Length} is too short for PADDED flag")
    else if padded then
        bufferedParser {
            let! padLen = Parser.pickByte

            if uint padLen >= fh.Length then
                return! Parser.failed $"Pad length {padLen} is greater than or equal to frame length {fh.Length}"
            else
                return (padLen, fh.Length - 1u)
        }
    else
        Parser.unit (0uy, fh.Length)

let streamId: uint32 Parser =
    Parser.beUint32 |> Parser.map ((&&&) FrameHeader.StreamIdMask)

let dataFrame (fh: FrameHeader) : DataBody Parser =
    bufferedParser {
        let! padLen, bodySize = paddingAndBodySize fh |> Parser.commit
        let! data = Parser.bytes bodySize

        let sliced =
            if padLen = 0uy then
                data
            else
                data.Slice(0, uint64 (bodySize - uint padLen))

        return { PadLength = padLen; Data = sliced }
    }

let priorityFrame: PriorityBody Parser =
    bufferedParser {
        let! first = Parser.beUint32
        let! weight = Parser.pickByte

        let exclusiveBit = first &&& 0x80000000u <> 0u
        let dependency = first &&& FrameHeader.StreamIdMask

        return { Exclusive = exclusiveBit; Dependency = dependency; Weight = weight }
    }

let headersFrame (fh: FrameHeader) : HeadersBody Parser =
    bufferedParser {
        let! padSize, bodySize = paddingAndBodySize fh |> Parser.commit

        let! priority =
            if FrameHeader.hasFlag HeadersFlags.PRIORITY fh then
                priorityFrame |> Parser.map ValueSome |> Parser.commit
            else
                Parser.unit ValueNone

        let fragmentSize =
            match priority with
            | ValueSome _ -> int bodySize - 5 - int padSize
            | ValueNone -> int bodySize - int padSize

        let mem = Memory(Array.zeroCreate fragmentSize)
        let! block = Parser.pickBuffer mem |> Parser.commit
        do! Parser.discard (uint64 padSize)

        let exclusive, dependency, weight =
            match priority with
            | ValueSome p -> p.Exclusive, p.Dependency, p.Weight
            | ValueNone -> false, 0u, 0uy

        return
            { PadLength = padSize
              Dependency = dependency
              Exclusive = exclusive
              Weight = weight
              FieldFragment = block }
    }


let resetFrame: ResetBody Parser =
    Parser.beUint32
    |> Parser.map LanguagePrimitives.EnumOfValue
    |> Parser.map (fun code -> { ErrorCode = code })


let inline private decodeSettingsFrame (fh: FrameHeader) (buf: ReadOnlySequence<byte>) =
    if fh.Length % 6u <> 0u then
        raise (FrameSizeError($"SETTINGS frame length {fh.Length} is not a multiple of 6"))
    else
        SettingsBody.decode (buf.Slice(0L, int64 fh.Length).ToArray().AsSpan())
        |> ValueOption.defaultWith (fun () -> raise (FrameSizeError "Invalid SETTINGS frame payload"))

let settingsFrame (fh: FrameHeader) : SettingsBody Parser =
    if fh.Length = 0u then
        Parser.unit { Settings = [] }
    else
        Parser.decodeExactly fh.Length (decodeSettingsFrame fh)

let pingFrame: PingBody Parser =
    bufferedParser {
        let mem = Memory(Array.zeroCreate 8)
        let! data = Parser.pickBuffer mem
        return { Data = data }
    }

let windowUpdateFrame: WindowUpdateBody Parser =
    Parser.beUint32
    |> Parser.map ((&&&) 0x7fffffffu)
    |> Parser.map (fun i -> { Increment = i })

let goAwayFrame (fh: FrameHeader) : GoAwayBody Parser =
    bufferedParser {
        let! last = streamId |> Parser.commit
        let! errCode = Parser.beUint32 |> Parser.commit
        let! debugData = Parser.bytes (fh.Length - 8u)

        return
            { Last = last
              ErrorCode = LanguagePrimitives.EnumOfValue errCode
              DebugData = debugData }
    }

let pushPromiseFrame (fh: FrameHeader) : PushPromiseBody Parser =
    bufferedParser {
        let! padSize, bodySize = paddingAndBodySize fh |> Parser.commit

        let! promised = streamId |> Parser.commit

        let blockSize = int bodySize - 4 - int padSize
        let! block = blockSize |> Array.zeroCreate |> Memory |> Parser.pickBuffer |> Parser.commit
        do! Parser.discard (uint64 padSize)

        return { PadLength = padSize; Promised = promised; FieldBlock = block }
    }

let continuationFrame (fh: FrameHeader) : ContinuationBody Parser =
    bufferedParser {
        let mem = Memory(Array.zeroCreate (int fh.Length))
        let! block = Parser.pickBuffer mem
        return { FieldFragment = block }
    }

let inline extensionFrame (fh: FrameHeader) : ExtensionBody Parser =
    Parser.bytes fh.Length |> Parser.map (fun data -> { ExtensionData = data })

let inline private validateFrameSize (expected: uint32) (header: FrameHeader) =
    if header.Length <> expected then
        raise (FrameSizeError($"Unexpected {header.Type} frame size: {header.Length}"))

let inline private validateMinFrameSize (minSize: uint32) (header: FrameHeader) =
    if header.Length < minSize then
        raise (FrameSizeError($"Unexpected {header.Type} frame size: {header.Length}"))

let frame (maxSize: uint32) : Frame Parser =
    bufferedParser {
        let! header = Parser.commit frameHeader

        match header.Type with
        | _ when header.Length > maxSize ->
            return raise (FrameSizeError $"Frame size {header.Length} exceeds maximum allowed size {maxSize}")
        | FrameType.DATA ->
            let! body = dataFrame header |> Parser.commit
            return { Header = header; Body = Data body }
        | FrameType.HEADERS ->
            let! body = headersFrame header |> Parser.commit
            return { Header = header; Body = Headers body }
        | FrameType.PRIORITY ->
            validateFrameSize 5u header
            let! body = priorityFrame |> Parser.commit
            return { Header = header; Body = Priority body }
        | FrameType.RST_STREAM ->
            validateFrameSize 4u header
            let! body = resetFrame |> Parser.commit
            return { Header = header; Body = Reset body }
        | FrameType.SETTINGS ->
            let! body = settingsFrame header |> Parser.commit
            return { Header = header; Body = Settings body }
        | FrameType.PUSH_PROMISE ->
            let! body = pushPromiseFrame header |> Parser.commit
            return { Header = header; Body = PushPromise body }
        | FrameType.PING ->
            validateFrameSize 8u header
            let! body = pingFrame |> Parser.commit
            return { Header = header; Body = Ping body }
        | FrameType.GOAWAY ->
            validateMinFrameSize 8u header
            let! body = goAwayFrame header |> Parser.commit
            return { Header = header; Body = GoAway body }
        | FrameType.WINDOW_UPDATE ->
            validateFrameSize 4u header
            let! body = windowUpdateFrame |> Parser.commit
            return { Header = header; Body = WindowUpdate body }
        | FrameType.CONTINUATION ->
            let! body = continuationFrame header |> Parser.commit
            return { Header = header; Body = Continuation body }
        | _ ->
            let! body = extensionFrame header |> Parser.commit
            return { Header = header; Body = Extension body }
    }
