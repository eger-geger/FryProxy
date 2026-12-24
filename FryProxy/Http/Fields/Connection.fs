namespace FryProxy.Http.Fields

open System
open FryProxy.Http
open FryProxy.Http.Version

[<Struct>]
type Connection =
    { Connection: string }

    [<Literal>]
    static let CloseToken = "close"

    [<Literal>]
    static let KeepAliveToken = "keep-alive"

    static member Close = { Connection = CloseToken }

    static member KeepAlive = { Connection = KeepAliveToken }

    static member CloseField: Field = FieldOf Connection.Close

    static member KeepAliveField: Field = FieldOf Connection.KeepAlive

    member this.IsClose = CloseToken = this.Connection

    member this.IsKeepAlive = KeepAliveToken = this.Connection

    interface IFieldModel<Connection> with
        static member Name = "Connection"
        member this.Encode() = this.Connection
        static member TryDecode value = Some { Connection = value }

module Connection =

    /// Determine weather connection over which a message was received can be reused based on
    /// message HTTP version and value (or absence) of the Connection header field.
    let isPersistent (ver: Version) (conn: Connection Option) =
        match conn with
        | Some(conn: Connection) -> (ver = HTTP11 && not conn.IsClose) || (ver = HTTP10 && conn.IsKeepAlive)
        | None -> ver = HTTP11

    /// Choose appropriate Connection header field for a message given a protocol.
    let makeField (httpVer: Version) (keepAlive: bool) =
        if not keepAlive && httpVer = HTTP11 then
            ValueSome Connection.CloseField
        elif keepAlive && httpVer = HTTP10 then
            ValueSome Connection.KeepAliveField
        else
            ValueNone
