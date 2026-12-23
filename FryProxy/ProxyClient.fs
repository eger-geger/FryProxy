module FryProxy.ProxyClient

open System.Net.Sockets
open FryProxy.Http
open FryProxy.IO
open FryProxy.IO.BufferedParser

/// Run HTTP request through proxy and return HTTP response.
let executeRequest ct (host: string, port) (request: RequestMessage) =
    task {
        let client = new TcpClient(AddressFamily.InterNetwork)
        do! client.ConnectAsync(host, port, ct)

        use cnx = StreamPipe.Borrow(client.GetStream())

        do! Message.encodeToPipeAsync request cnx.Writer |> ValueTask.ignore<_>
        
        let! resp = Parser.run cnx.Reader Parse.response

        return resp, client
    }
