using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipelines;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Kitopia.Feature.DeviceCommunication.Diagnostics;
using Kitopia.Feature.DeviceCommunication.Protocol;
using Kitopia.Feature.DeviceCommunication.Security;

namespace Kitopia.Feature.DeviceCommunication.Transport;

public sealed class TcpLocalDataListener : ILocalDataTransport
{
    private const string LogCategory = "TcpLocalDataListener";
    private const int MaximumConcurrentConnections = 32;
    private const int PreferredTcpPort = 53317;
    private const long MinimumBytesPerWindow = 64 * 1024;
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan EnvelopeTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ReadWindow = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(5);
    private static readonly SslApplicationProtocol ApplicationProtocol = new("kitopia-local-data");
    private static readonly SslApplicationProtocol AttachmentProtocol = new("kitopia-attachment-resume/1");
    private static readonly SslProtocols EnabledProtocols = SslProtocols.Tls13 | SslProtocols.Tls12;
    private static readonly StreamPipeReaderOptions InboundPipeReaderOptions = new(
        bufferSize: 256 * 1024,
        minimumReadSize: 64 * 1024,
        leaveOpen: true);

    private readonly object _sync = new();
    private readonly ProtocolSession _protocolSession;
    private readonly DeviceTransportSecurity _transportSecurity;
    private readonly IRemoteIdentityResolver _remoteIdentityResolver;
    private int _activeConnections;
    private int _port;

    private TcpListener? _listener;
    private X509Certificate2? _certificate;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;

    public TcpLocalDataListener(
        ProtocolSession protocolSession,
        DeviceTransportSecurity transportSecurity,
        IRemoteIdentityResolver remoteIdentityResolver)
    {
        _protocolSession = protocolSession;
        _transportSecurity = transportSecurity;
        _remoteIdentityResolver = remoteIdentityResolver;
    }

    public int Port
    {
        get
        {
            lock (_sync)
            {
                return _port;
            }
        }
    }

    public bool IsRunning { get; private set; }

    public LocalDataTransportProtocol Protocol => LocalDataTransportProtocol.Tcp;

    public async Task<bool> StartAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            lock (_sync)
            {
                if (IsRunning)
                {
                    return true;
                }

                _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                _certificate = _transportSecurity.CreateIdentityCertificate("CN=Kitopia-Local-Tcp");
            }

            var listener = new TcpListener(IPAddress.IPv6Any, PreferredTcpPort);
            listener.Server.DualMode = true;
            listener.Server.ExclusiveAddressUse = true;
            try
            {
                listener.Start();
            }
            catch (SocketException exception) when (exception.SocketErrorCode == SocketError.AddressAlreadyInUse)
            {
                listener.Stop();
                listener = new TcpListener(IPAddress.IPv6Any, 0);
                listener.Server.DualMode = true;
                listener.Server.ExclusiveAddressUse = true;
                listener.Start();
            }

            if (listener.LocalEndpoint is not IPEndPoint localEndPoint)
            {
                listener.Stop();
                throw new InvalidOperationException("Failed to resolve local TCP endpoint.");
            }

            lock (_sync)
            {
                _listener = listener;
                _port = localEndPoint.Port;
                _acceptTask = Task.Run(() => AcceptLoop(listener, _cts!.Token), _cts.Token);
                IsRunning = true;
            }

            DeviceCommunicationDiagnostics.Info(LogCategory, $"TCP local listener started on port {Port}.");
            return true;
        }
        catch (Exception exception)
        {
            DeviceCommunicationDiagnostics.Error(LogCategory, "TCP local listener start failed.", exception);
            await StopAsync().ConfigureAwait(false);
            return false;
        }
    }

    public async Task SendAsync(
        ReadOnlyMemory<byte> payload,
        IPEndPoint remoteEndPoint,
        string? remoteIdentityPublicKey = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(remoteEndPoint);
        if (string.IsNullOrWhiteSpace(remoteIdentityPublicKey))
        {
            throw new ArgumentException("Remote identity public key is required.", nameof(remoteIdentityPublicKey));
        }

        if (payload.IsEmpty)
        {
            return;
        }

        using var sendCancellation = CreateSendCancellation(cancellationToken);
        cancellationToken = sendCancellation.Token;
        using var client = new TcpClient(remoteEndPoint.AddressFamily);
        await ConnectAsync(client, remoteEndPoint, cancellationToken);
        await using var sslStream = await AuthenticateAsClientAsync(
            client,
            remoteIdentityPublicKey.Trim(),
            cancellationToken);
        await sslStream.WriteAsync(payload, cancellationToken);
        await CompleteSendAsync(sslStream, remoteEndPoint, cancellationToken);
    }

    public async Task SendAsync(
        PipeReader payloadReader,
        IPEndPoint remoteEndPoint,
        string? remoteIdentityPublicKey = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(payloadReader);
        ArgumentNullException.ThrowIfNull(remoteEndPoint);
        if (string.IsNullOrWhiteSpace(remoteIdentityPublicKey))
        {
            throw new ArgumentException("Remote identity public key is required.", nameof(remoteIdentityPublicKey));
        }

        using var sendCancellation = CreateSendCancellation(cancellationToken);
        cancellationToken = sendCancellation.Token;
        using var client = new TcpClient(remoteEndPoint.AddressFamily);
        await ConnectAsync(client, remoteEndPoint, cancellationToken);
        await using var sslStream = await AuthenticateAsClientAsync(
            client,
            remoteIdentityPublicKey.Trim(),
            cancellationToken);
        await payloadReader.CopyToAsync(sslStream, cancellationToken);
        await CompleteSendAsync(sslStream, remoteEndPoint, cancellationToken);
    }

    internal async Task<long?> ExchangeAttachmentAsync(PipeReader request, IPEndPoint remoteEndPoint,
        string remoteIdentityPublicKey, CancellationToken token)
    {
        using var sendCancellation = CreateSendCancellation(token);
        token = sendCancellation.Token;
        using var client = new TcpClient(remoteEndPoint.AddressFamily);
        using (var connectCancellation = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            connectCancellation.CancelAfter(AttachmentTransfer.ConnectTimeout);
            try
            {
                await ConnectAsync(client, remoteEndPoint, connectCancellation.Token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new TcpConnectException(new SocketException((int)SocketError.TimedOut));
            }
        }
        await using var sslStream = await AuthenticateAsClientAsync(client, remoteIdentityPublicKey, token,
            negotiateAttachments: true);
        if (sslStream.NegotiatedApplicationProtocol != AttachmentProtocol)
        {
            return null;
        }

        await request.CopyToAsync(sslStream, token);
        var response = new byte[sizeof(long)];
        await sslStream.ReadExactlyAsync(response, token);
        return BinaryPrimitives.ReadInt64LittleEndian(response);
    }

    public async Task StopAsync()
    {
        Task? acceptTask;
        TcpListener? listener;
        CancellationTokenSource? cancellation;

        lock (_sync)
        {
            if (!IsRunning && _listener is null)
            {
                return;
            }

            IsRunning = false;
            cancellation = _cts;
            listener = _listener;
            _listener = null;
            acceptTask = _acceptTask;
            _acceptTask = null;
        }

        cancellation?.Cancel();
        listener?.Stop();

        if (acceptTask is not null)
        {
            try
            {
                await acceptTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }

        lock (_sync)
        {
            _cts?.Dispose();
            _cts = null;
            _certificate?.Dispose();
            _certificate = null;
            _port = 0;
        }

        DeviceCommunicationDiagnostics.Info(LogCategory, "TCP local listener stopped.");
    }

    public void Dispose()
    {
        StopAsync().GetAwaiter().GetResult();
    }

    private CancellationTokenSource CreateSendCancellation(CancellationToken token)
    {
        lock (_sync)
        {
            return CancellationTokenSource.CreateLinkedTokenSource(token, _cts?.Token ?? default);
        }
    }

    private static async Task ConnectAsync(TcpClient client, IPEndPoint remoteEndPoint, CancellationToken token)
    {
        try
        {
            await client.ConnectAsync(remoteEndPoint.Address, remoteEndPoint.Port, token);
        }
        catch (SocketException exception)
        {
            throw new TcpConnectException(exception);
        }
    }

    private async Task<SslStream> AuthenticateAsClientAsync(
        TcpClient client,
        string expectedRemoteIdentity,
        CancellationToken token,
        bool negotiateAttachments = false)
    {
        X509Certificate2? localCertificate;
        lock (_sync)
        {
            localCertificate = _certificate;
        }

        if (localCertificate is null)
        {
            throw new InvalidOperationException("TCP local certificate is not ready.");
        }

        var remoteEndPoint = client.Client.RemoteEndPoint;
        var stream = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);
        try
        {
            using var handshakeCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
            handshakeCancellation.CancelAfter(HandshakeTimeout);
            await stream.AuthenticateAsClientAsync(
                new SslClientAuthenticationOptions
                {
                    TargetHost = "Kitopia-Local-Tcp",
                    EnabledSslProtocols = EnabledProtocols,
                    ApplicationProtocols = negotiateAttachments ? [AttachmentProtocol, ApplicationProtocol] : [ApplicationProtocol],
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                    // Device certificates are pinned by public key, independently of the peer's CA issuer list.
                    ClientCertificateContext = SslStreamCertificateContext.Create(
                        localCertificate, additionalCertificates: null, offline: true),
                    RemoteCertificateValidationCallback = (_, remoteCertificate, _, _) =>
                    {
                        var valid = _transportSecurity.ValidateRemoteCertificate(remoteCertificate, expectedRemoteIdentity);
                        if (!valid)
                        {
                            DeviceCommunicationDiagnostics.Warning(LogCategory,
                                $"Rejected TLS server certificate from {remoteEndPoint}: certificate is missing or does not match the expected device identity.");
                        }

                        return valid;
                    }
                },
                handshakeCancellation.Token);

            if (stream.NegotiatedApplicationProtocol != ApplicationProtocol &&
                (!negotiateAttachments || stream.NegotiatedApplicationProtocol != AttachmentProtocol))
            {
                throw new AuthenticationException(
                    $"TCP ALPN negotiation failed. Expected={ApplicationProtocol}, Actual={stream.NegotiatedApplicationProtocol}.");
            }

            return stream;
        }
        catch (Exception exception)
        {
            if (!token.IsCancellationRequested)
            {
                DeviceCommunicationDiagnostics.Error(LogCategory,
                    $"TCP client TLS handshake failed for {remoteEndPoint}.", exception);
            }

            await stream.DisposeAsync();
            if (exception is OperationCanceledException && !token.IsCancellationRequested)
            {
                throw new TimeoutException("TCP TLS handshake timed out.", exception);
            }

            throw;
        }
    }

    private async Task AcceptLoop(TcpListener listener, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                var client = await listener.AcceptTcpClientAsync(token);
                if (Interlocked.Increment(ref _activeConnections) > MaximumConcurrentConnections)
                {
                    Interlocked.Decrement(ref _activeConnections);
                    client.Dispose();
                    continue;
                }

                _ = Task.Run(async () =>
                {
                    try
                    {
                        await HandleClientAsync(client, token);
                    }
                    finally
                    {
                        Interlocked.Decrement(ref _activeConnections);
                    }
                });
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception exception)
            {
                DeviceCommunicationDiagnostics.Error(LogCategory, "TCP local listener accept failed.", exception);
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken token)
    {
        using (client)
        {
            var remoteEndPoint = client.Client.RemoteEndPoint as IPEndPoint;
            var stage = "identity resolution";
            try
            {
                if (remoteEndPoint is null)
                {
                    return;
                }

                var expectedRemoteIdentityPublicKey =
                    _remoteIdentityResolver.ResolveExpectedIdentityPublicKey(remoteEndPoint);
                if (string.IsNullOrWhiteSpace(expectedRemoteIdentityPublicKey))
                {
                    DeviceCommunicationDiagnostics.Warning(LogCategory,
                        $"Rejected TCP connection from {remoteEndPoint}: no discovered device identity matches the source address.");
                    return;
                }

                X509Certificate2? certificate;
                lock (_sync)
                {
                    certificate = _certificate;
                }

                if (certificate is null)
                {
                    throw new InvalidOperationException("TCP local certificate is not ready.");
                }

                stage = "TLS handshake";
                var serverCertificateContext = SslStreamCertificateContext.Create(
                    certificate,
                    additionalCertificates: null,
                    offline: true);
                await using var sslStream = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);
                using var handshakeCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
                handshakeCancellation.CancelAfter(HandshakeTimeout);
                await sslStream.AuthenticateAsServerAsync(
                    new SslServerAuthenticationOptions
                    {
                        ServerCertificateContext = serverCertificateContext,
                        ClientCertificateRequired = true,
                        EnabledSslProtocols = EnabledProtocols,
                        ApplicationProtocols = _protocolSession.AcceptsAttachmentExchanges
                            ? [AttachmentProtocol, ApplicationProtocol] : [ApplicationProtocol],
                        CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                        RemoteCertificateValidationCallback = (_, remoteCertificate, _, _) =>
                        {
                            var valid = _transportSecurity.ValidateRemoteCertificate(remoteCertificate, expectedRemoteIdentityPublicKey);
                            if (!valid)
                            {
                                DeviceCommunicationDiagnostics.Warning(LogCategory,
                                    $"Rejected TLS client certificate from {remoteEndPoint}: certificate is missing or does not match the discovered device identity.");
                            }

                            return valid;
                        }
                    },
                    handshakeCancellation.Token);

                var isAttachmentExchange = sslStream.NegotiatedApplicationProtocol == AttachmentProtocol;
                if (!isAttachmentExchange && sslStream.NegotiatedApplicationProtocol != ApplicationProtocol)
                {
                    throw new AuthenticationException(
                        $"TCP ALPN negotiation failed. Expected={ApplicationProtocol}, Actual={sslStream.NegotiatedApplicationProtocol}.");
                }

                stage = "frame receive";
                var reader = PipeReader.Create(sslStream, InboundPipeReaderOptions);
                Exception? readerError = null;
                try
                {
                    await _protocolSession.HandleAsync(
                        new RateLimitedPipeReader(reader),
                        expectedRemoteIdentityPublicKey,
                        token,
                        envelopeTimeout: EnvelopeTimeout,
                        replyAsync: isAttachmentExchange ? (value, cancellationToken) =>
                        {
                            var response = new byte[sizeof(long)];
                            BinaryPrimitives.WriteInt64LittleEndian(response, value);
                            return sslStream.WriteAsync(response, cancellationToken);
                        } : null);
                }
                catch (Exception ex)
                {
                    readerError = ex;
                    throw;
                }
                finally
                {
                    await reader.CompleteAsync(readerError);
                }

                if (isAttachmentExchange)
                {
                    return;
                }

                stage = "TLS shutdown";
                using var closeCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
                closeCancellation.CancelAfter(CloseTimeout);
                await CompleteReceiveAsync(sslStream, remoteEndPoint, closeCancellation.Token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception exception)
            {
                DeviceCommunicationDiagnostics.Error(
                    LogCategory,
                    $"TCP local listener stream handling failed for {remoteEndPoint} during {stage}.",
                    exception);
            }
        }
    }

    private static async Task CompleteSendAsync(
        SslStream sslStream,
        IPEndPoint remoteEndPoint,
        CancellationToken cancellationToken)
    {
        using var closeCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        closeCancellation.CancelAfter(CloseTimeout);
        try
        {
            await sslStream.FlushAsync(closeCancellation.Token);
            await sslStream.ShutdownAsync().WaitAsync(closeCancellation.Token);

            var buffer = new byte[1];
            while (await sslStream.ReadAsync(buffer, closeCancellation.Token) != 0)
            {
                closeCancellation.Token.ThrowIfCancellationRequested();
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // TLS close is best effort after the payload write, not an application receipt.
            DeviceCommunicationDiagnostics.Debug(LogCategory, $"TLS shutdown timed out for {remoteEndPoint}.");
        }
        catch (IOException exception)
        {
            if (!IsExpectedTlsShutdownIOException(exception))
            {
                DeviceCommunicationDiagnostics.Debug(LogCategory,
                    $"TLS shutdown failed when sending to {remoteEndPoint}: {exception.Message}");
            }
        }
        catch (AuthenticationException exception)
        {
            DeviceCommunicationDiagnostics.Debug(LogCategory,
                $"TLS shutdown auth failed when sending to {remoteEndPoint}: {exception.Message}");
        }
    }

    private static async Task CompleteReceiveAsync(
        SslStream sslStream,
        IPEndPoint remoteEndPoint,
        CancellationToken cancellationToken)
    {
        try
        {
            await sslStream.FlushAsync(cancellationToken);
            await sslStream.ShutdownAsync();
        }
        catch (IOException exception)
        {
            if (IsExpectedTlsShutdownIOException(exception))
            {
                return;
            }

            DeviceCommunicationDiagnostics.Debug(
                LogCategory,
                $"Server-side TLS close failed for {remoteEndPoint}: {exception.Message}");
        }
        catch (AuthenticationException exception)
        {
            DeviceCommunicationDiagnostics.Debug(
                LogCategory,
                $"Server-side TLS shutdown auth failure for {remoteEndPoint}: {exception.Message}");
        }
    }

    private static bool IsExpectedTlsShutdownIOException(IOException exception)
    {
        return exception.InnerException is SocketException
        {
            SocketErrorCode: SocketError.ConnectionReset or
            SocketError.ConnectionAborted or
            SocketError.OperationAborted or
            SocketError.Shutdown
        };
    }

    private sealed class RateLimitedPipeReader : PipeReader
    {
        private readonly PipeReader _inner;
        private ReadOnlySequence<byte> _lastBuffer;
        private long _windowStarted = Stopwatch.GetTimestamp();
        private long _windowBytes;

        public RateLimitedPipeReader(PipeReader inner)
        {
            _inner = inner;
        }

        public override void AdvanceTo(SequencePosition consumed) => AdvanceTo(consumed, consumed);

        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
        {
            _windowBytes += _lastBuffer.Slice(0, consumed).Length;
            _inner.AdvanceTo(consumed, examined);
        }

        public override void CancelPendingRead() => _inner.CancelPendingRead();

        public override void Complete(Exception? exception = null) => _inner.Complete(exception);

        public override ValueTask CompleteAsync(Exception? exception = null) => _inner.CompleteAsync(exception);

        public override async ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            var readBudget = GetReadBudget();
            using var readCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            readCancellation.CancelAfter(readBudget);
            try
            {
                var result = await _inner.ReadAsync(readCancellation.Token);
                if (result.IsCanceled)
                {
                    throw new OperationCanceledException(readCancellation.Token);
                }

                _lastBuffer = result.Buffer;
                return result;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("TCP peer stopped making progress during frame receive.");
            }
        }

        public override bool TryRead(out ReadResult result)
        {
            _ = GetReadBudget();
            if (!_inner.TryRead(out result))
            {
                return false;
            }

            _lastBuffer = result.Buffer;
            return true;
        }

        private TimeSpan GetReadBudget()
        {
            var elapsed = Stopwatch.GetElapsedTime(_windowStarted);
            if (elapsed >= ReadWindow)
            {
                if (_windowBytes < MinimumBytesPerWindow)
                {
                    throw new TimeoutException("TCP peer transfer rate is below the minimum receive rate.");
                }

                _windowStarted = Stopwatch.GetTimestamp();
                _windowBytes = 0;
                elapsed = TimeSpan.Zero;
            }

            return _windowBytes < MinimumBytesPerWindow ? ReadWindow - elapsed : ReadWindow;
        }
    }
}
