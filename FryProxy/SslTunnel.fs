namespace FryProxy

open System
open System.IO
open System.IO.Pipelines
open System.Net.Security
open System.Security.Cryptography.X509Certificates
open System.Threading.Tasks
open FryProxy.Http
open FryProxy.Extension
open FryProxy.IO
open FryProxy.Pipeline
open Microsoft.FSharp.Core

/// Transmits encrypted HTTP traffic between client and server over persistent connection(s).
/// Applies a chain of request handlers to decrypted HTTP traffic if capable.
/// Terminates if the client remains idle for longer than the given inactivity timeout.
type 'T Tunnel = delegate of handler: 'T RequestHandlerChain * idleTimeout: TimeSpan -> Task

/// Creates long-lived TCP connections to destination, performing initial setup on newly established ones.
type TunnelConnectionFactory = delegate of (Stream -> Stream ValueTask) * Target -> IPooledConnection ValueTask

/// Creates a tunnel for transmitting encrypted traffic between client and target.
type 'T TunnelFactory = delegate of TunnelConnectionFactory * Target * client: IConnection -> 'T Tunnel ValueTask

/// Opaque tunnel blindly copies traffic between client and server in both directions without invoking handlers.
module OpaqueTunnel =

    /// Copy buffered stream content until end of stream is reached.
    let copy (src: PipeReader) (dst: Stream) =
        task {
            try
                let! _ = src.CopyToAsync dst
                do ()
            with :? EndOfStreamException ->
                do ()
        }

    /// Blindly copy content between client and server in both directions until either some stream reached end
    /// or gets disconnected or client does not send anything for longer than timeout.
    let transmit (inbound: IConnection) (outbound: IPooledConnection) (timeout: TimeSpan) : Task =
        task {
            inbound.Stream.ReadTimeout <- int timeout.TotalMilliseconds

            try
                let! _ = copy inbound.Reader outbound.Stream
                and! _ = copy outbound.Reader inbound.Stream
                ()
            finally
                do outbound.Close()
        }

    /// Create an opaque tunnel between client and server from connections.
    let establish (connector: TunnelConnectionFactory) target inbound =
        ValueTask.FromTask
        <| task {
            let! outbound = connector.Invoke(ValueTask.FromResult<_>, target)
            return Tunnel(fun _ -> transmit inbound outbound)
        }

    /// Opaque tunnel factory.
    let Factory = TunnelFactory(establish)

module TransparentTunnel =

    /// Explore HTTP traffic transmitted between client and server by passing it through the chain of request handlers.
    /// Stop either when any of the connections is lost (with a corresponding exception propagating to the caller) or
    /// it was explicitly closed via the corresponding header field or a client did not send anything for longer than timeout.
    let transmit
        (authOpt: SslServerAuthenticationOptions)
        (inbound: IConnection)
        (connect: Target -> IPooledConnection ValueTask)
        (chain: _ RequestHandlerChain)
        (timeout: TimeSpan)
        : Task =
        task {
            use sslClientStream = new SslStream(inbound.Stream, false)
            do! sslClientStream.AuthenticateAsServerAsync(authOpt)

            use outbound = StreamPipe.Borrow(sslClientStream)

            let servePersistentConn () =
                task {
                    let! ctx = Handlers.proxyHttpMessage connect chain outbound
                    return ctx.KeepClientConnection
                }

            while! servePersistentConn () do
                do! sslClientStream.WaitInputAsync timeout
        }

    let authenticate (options: SslClientAuthenticationOptions) (stream: Stream) =
        ValueTask.FromTask
        <| task {
            let sslStream = new SslStream(stream, false)
            do! sslStream.AuthenticateAsClientAsync(options)

            return sslStream :> Stream
        }

    /// Establish a transparent tunnel between client and server acting as a middleman and authenticating to
    /// both using the provided options.
    let establish
        (clientOpt: SslClientAuthenticationOptions)
        (serverOpt: SslServerAuthenticationOptions)
        (connector: TunnelConnectionFactory)
        (target: Target)
        (inbound: IConnection)
        =
        let targetOpt =
            SslClientAuthenticationOptions(
                TargetHost = target.Host,
                AllowTlsResume = clientOpt.AllowTlsResume,
                AllowRenegotiation = clientOpt.AllowRenegotiation,
                ClientCertificates = clientOpt.ClientCertificates,
                EnabledSslProtocols = clientOpt.EnabledSslProtocols,
                ApplicationProtocols = clientOpt.ApplicationProtocols,
                CertificateChainPolicy = clientOpt.CertificateChainPolicy,
                ClientCertificateContext = clientOpt.ClientCertificateContext,
                CertificateRevocationCheckMode = clientOpt.CertificateRevocationCheckMode,
                LocalCertificateSelectionCallback = clientOpt.LocalCertificateSelectionCallback,
                RemoteCertificateValidationCallback = clientOpt.RemoteCertificateValidationCallback
            )

        let connect target =
            connector.Invoke(authenticate targetOpt, target)

        ValueTask.FromTask
        <| task {
            use! conn = connect target // validate and pre-allocate connection
            do ignore conn
            return Tunnel(transmit serverOpt inbound connect)
        }

    /// Create the transparent tunnel factory using provided authentication options.
    let Factory clientAuthenticationOptions serverAuthenticationOptions =
        TunnelFactory(establish clientAuthenticationOptions serverAuthenticationOptions)

    /// Initializes factory with authentication options such that all remote certificates (client and server) are
    /// trusted and provided certificate is offered to the client when establishing a tunnel.
    let NaiveFactoryWithServerCertificate (certificate: X509Certificate) =
        let trustAll _ _ _ _ = true

        Factory
        <| SslClientAuthenticationOptions(RemoteCertificateValidationCallback = trustAll)
        <| SslServerAuthenticationOptions(
            ServerCertificate = certificate,
            RemoteCertificateValidationCallback = trustAll
        )

    /// <summary>
    /// Provides <see cref="NaiveFactoryWithServerCertificate"/> a temporary self-signed certificate.
    /// </summary>
    let NaiveFactoryWithSelfSignedCertificate () =
        Certificate.ProxyDefault() |> NaiveFactoryWithServerCertificate

    /// <summary>A shorthand for <see cref="NaiveFactoryWithSelfSignedCertificate"/></summary>
    let DefaultFactory () = NaiveFactoryWithSelfSignedCertificate()
