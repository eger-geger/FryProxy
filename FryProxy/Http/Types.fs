namespace FryProxy.Http

[<Struct>]
type HttpVersion = private HttpVersion of byte

/// Request destination host and optional port
[<Struct>]
type Target =
    { Host: string
      Port: int ValueOption }

    override this.ToString() =
        let suffix =
            this.Port |> ValueOption.map (sprintf ":%d") |> ValueOption.defaultValue ""

        this.Host + suffix

[<RequireQualifiedAccess>]
module Target =

    // Initialize request target from host and port.
    let create host port = { Host = host; Port = port }

/// First HTTP message line.
type StartLine =

    /// HTTP version.
    abstract member Version: HttpVersion

[<AutoOpen>]
module Constants =
    let HTTP10 = HttpVersion 0x10uy
    let HTTP11 = HttpVersion 0x11uy
    let HTTP2 = HttpVersion 0x20uy
