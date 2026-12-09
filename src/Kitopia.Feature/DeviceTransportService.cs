using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using Kitopia.Feature.DeviceCommunication.Discovery;
using Kitopia.Feature.DeviceCommunication.Protocol;
using Kitopia.Feature.DeviceCommunication.Transport;

namespace Kitopia.Feature.DeviceCommunication;

public sealed class DeviceTransportService
{
    private readonly ILocalDataListener _localDataListener;
    private readonly IDeviceDiscoveryService _deviceDiscoveryService;
    private readonly IBluetoothTextChatService? _bluetoothTextChatService;
    private readonly TimeProvider _timeProvider;

    public DeviceTransportService(
        ILocalDataListener localDataListener,
        IDeviceDiscoveryService deviceDiscoveryService,
        IBluetoothTextChatService? bluetoothTextChatService = null,
        TimeProvider? timeProvider = null)
    {
        _localDataListener = localDataListener;
        _deviceDiscoveryService = deviceDiscoveryService;
        _bluetoothTextChatService = bluetoothTextChatService;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    internal bool HasLanEndpoint(string deviceId) => ResolveLanEndpoint(deviceId) is not null;

    public Task SendAsync(
        string deviceId,
        DataEnvelope envelope,
        Stream? payloadStream = null,
        Func<long, long, ValueTask>? progressCallback = null,
        CancellationToken cancellationToken = default)
    {
        var device = ResolveDevice(deviceId);
        var endpoint = GetLanEndpoint(device) ??
                       throw new InvalidOperationException("Invalid target address or port.");

        return SendLanAsync(device.Id, endpoint, envelope, payloadStream, progressCallback, cancellationToken);
    }

    private Task SendLanAsync(string deviceId, IPEndPoint endpoint, DataEnvelope envelope, Stream? payloadStream,
        Func<long, long, ValueTask>? progress, CancellationToken cancellationToken)
    {
        var sender = new ProtocolSender((reader, token) =>
            _localDataListener.SendAsync(LocalDataTransportProtocol.Tcp, reader, endpoint, deviceId, token));
        return sender.SendAsync(envelope, payloadStream, progress, cancellationToken);
    }

    public async Task SendTextChatAsync(
        string deviceId,
        DataEnvelope envelope,
        string text,
        CancellationToken cancellationToken = default,
        ChatTransportPreference transportPreference = ChatTransportPreference.Automatic)
    {
        var device = ResolveDevice(deviceId);
        var hasLocalNetworkEndpoint = device.TcpPort is > 0 and <= 65535 &&
                                     SelectTransportAddress(device) != IPAddress.None;
        var hasBluetoothTransport = device.HasBluetooth && _bluetoothTextChatService is not null;
        var useBluetooth = transportPreference switch
        {
            ChatTransportPreference.Automatic => !hasLocalNetworkEndpoint,
            ChatTransportPreference.LocalNetwork => false,
            ChatTransportPreference.Bluetooth => true,
            _ => throw new ArgumentOutOfRangeException(nameof(transportPreference), transportPreference, null)
        };

        if (useBluetooth)
        {
            if (!device.HasBluetooth)
            {
                throw new InvalidOperationException("The target device is not reachable over Bluetooth.");
            }

            if (_bluetoothTextChatService is null)
            {
                throw new InvalidOperationException("Bluetooth text transport is unavailable.");
            }

            await _bluetoothTextChatService.SendTextAsync(device.Id, text, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!hasLocalNetworkEndpoint)
        {
            throw new InvalidOperationException("The target device is not reachable over the local network.");
        }

        try
        {
            await SendAsync(deviceId, envelope, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (TcpConnectException) when (transportPreference == ChatTransportPreference.Automatic &&
                                          hasBluetoothTransport && !cancellationToken.IsCancellationRequested)
        {
            await _bluetoothTextChatService!.SendTextAsync(device.Id, text, cancellationToken).ConfigureAwait(false);
        }
    }

    internal async Task SendAttachmentAsync(string deviceId, DataEnvelope envelope, Stream payloadStream, long sizeBytes,
        bool isDirectImage, Func<long, long, ValueTask>? reportProgress, CancellationToken cancellationToken)
    {
        if (isDirectImage && ResolveLanEndpoint(deviceId) is null)
        {
            throw new InvalidOperationException("The target device is not reachable over the local network.");
        }

        if (!payloadStream.CanRead || !payloadStream.CanSeek || sizeBytes < 0 ||
            payloadStream.Length - payloadStream.Position != sizeBytes)
        {
            throw new InvalidOperationException("Attachment does not match its declared length or is not seekable.");
        }

        var start = payloadStream.Position;
        var initial = true;
        var lastConfirmedProgress = _timeProvider.GetTimestamp();
        long lastOffset = 0;
        var preferIpv6 = true;
        Exception? lastFailure = null;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long? offset = null;
            var legacy = false;
            try
            {
                var sequence = initial && isDirectImage ? AttachmentTransfer.BeginImage : AttachmentTransfer.Query;
                offset = await ExchangeAttachmentAsync(deviceId, envelope, sequence, null, null, preferIpv6, cancellationToken);
                legacy = offset is null;
            }
            catch (Exception ex) when (CanRetryAttachment(ex) && !cancellationToken.IsCancellationRequested)
            {
                lastFailure = ex;
                if (ex is TcpConnectException) preferIpv6 = !preferIpv6;
            }

            if (legacy)
            {
                if (!initial) throw new InvalidOperationException("The peer no longer supports attachment resumption.");
                var endpoint = ResolveLanEndpoint(deviceId, preferIpv6) ??
                               throw new InvalidOperationException("The target device is not reachable over the local network.");
                await SendLanAsync(deviceId, endpoint, envelope, payloadStream, reportProgress, cancellationToken);
                return;
            }
            if (offset == AttachmentTransfer.Completed)
            {
                if (initial) throw new InvalidDataException("A new attachment was already marked complete by the peer.");
                return;
            }
            if (offset < AttachmentTransfer.Completed || offset == AttachmentTransfer.Missing ||
                offset > sizeBytes || (offset >= 0 && offset < lastOffset))
            {
                throw new InvalidDataException("The peer rejected the attachment or no longer has its receive session.");
            }

            // After a long send whose reply was lost, let the receiver confirm progress before expiring.
            if (offset is >= 0) ConfirmProgress(offset.Value);
            if (_timeProvider.GetElapsedTime(lastConfirmedProgress) >= AttachmentTransfer.IdleLifetime)
                throw new TimeoutException("The attachment could not resume before the session timed out.", lastFailure);

            if (offset is >= 0)
            {
                initial = false;
                payloadStream.Position = start + offset.Value;
                long? result = null;
                try
                {
                    result = await ExchangeAttachmentAsync(deviceId, envelope, offset.Value, payloadStream,
                        reportProgress is null ? null : (sent, _) => reportProgress(offset.Value + sent, sizeBytes),
                        preferIpv6, cancellationToken);
                }
                catch (Exception ex) when (CanRetryAttachment(ex) && !cancellationToken.IsCancellationRequested)
                {
                    lastFailure = ex;
                    if (ex is TcpConnectException) preferIpv6 = !preferIpv6;
                }

                if (result == AttachmentTransfer.Completed) return;
                if (result < AttachmentTransfer.Completed || result == AttachmentTransfer.Missing || result > sizeBytes)
                    throw new InvalidDataException("The peer could not commit the attachment.");
                if (result is >= 0) ConfirmProgress(result.Value);
            }

            await Task.Delay(AttachmentTransfer.ReconnectInterval, cancellationToken);
        }

        void ConfirmProgress(long offset)
        {
            if (offset <= lastOffset) return;
            lastOffset = offset;
            lastConfirmedProgress = _timeProvider.GetTimestamp();
        }
    }

    private async Task<long?> ExchangeAttachmentAsync(string deviceId, DataEnvelope envelope, long sequence,
        Stream? payloadStream, Func<long, long, ValueTask>? progress, bool preferIpv6, CancellationToken token)
    {
        // Resolve again after every interruption; the same identity can return on a different address/port.
        var endpoint = ResolveLanEndpoint(deviceId, preferIpv6) ?? throw new IOException("No authenticated LAN endpoint is available.");
        using var idle = new CancellationTokenSource();
        using var exchange = CancellationTokenSource.CreateLinkedTokenSource(token, idle.Token);
        var deadline = _timeProvider.CreateTimer(_ => idle.Cancel(), null,
            AttachmentTransfer.ExchangeIdleTimeout, Timeout.InfiniteTimeSpan);
        long? result = null;
        var sender = new ProtocolSender(async (reader, cancellationToken) =>
        {
            result = await _localDataListener.ExchangeAttachmentAsync(reader, endpoint, deviceId, cancellationToken);
        });
        try
        {
            await sender.SendAsync(new DataEnvelope
            {
                Route = envelope.Route,
                Command = envelope.Command,
                StreamType = envelope.StreamType,
                ChannelId = envelope.ChannelId,
                Sequence = sequence,
                ContentType = envelope.ContentType,
                Metadata = envelope.Metadata
            }, payloadStream, payloadStream is null ? null : async (sent, total) =>
            {
                deadline.Change(AttachmentTransfer.ExchangeIdleTimeout, Timeout.InfiniteTimeSpan);
                if (progress is not null) await progress(sent, total);
            }, exchange.Token);
            return result;
        }
        catch (OperationCanceledException ex) when (!token.IsCancellationRequested && idle.IsCancellationRequested)
        {
            throw new TimeoutException("The attachment connection stopped making progress.", ex);
        }
        finally
        {
            await deadline.DisposeAsync();
        }
    }

    private static bool CanRetryAttachment(Exception exception) => exception is TimeoutException ||
        exception is IOException && exception.InnerException is not AuthenticationException;

    private IPEndPoint? ResolveLanEndpoint(string deviceId, bool preferIpv6 = true)
    {
        var device = _deviceDiscoveryService.Devices.FirstOrDefault(item =>
            string.Equals(item.Id, deviceId, StringComparison.Ordinal));
        return device is null ? null : GetLanEndpoint(device, preferIpv6);
    }

    private static IPEndPoint? GetLanEndpoint(DiscoveredDevice device, bool preferIpv6 = true)
    {
        var port = device.TcpPort;
        var address = !preferIpv6 && device.Ipv4Address != IPAddress.None
            ? device.Ipv4Address : SelectTransportAddress(device);
        return port is > 0 and <= 65535 && address != IPAddress.None ? new IPEndPoint(address, port) : null;
    }

    private DiscoveredDevice ResolveDevice(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            throw new InvalidOperationException("Invalid target device identity.");
        }

        var device = _deviceDiscoveryService.Devices.FirstOrDefault(item =>
            string.Equals(item.Id, deviceId, StringComparison.Ordinal));
        if (device is null)
        {
            throw new InvalidOperationException("Target device is not available.");
        }

        return device;
    }

    private static IPAddress SelectTransportAddress(DiscoveredDevice device)
    {
        if (Socket.OSSupportsIPv6 && device.Ipv6Address != IPAddress.None)
        {
            return device.Ipv6Address;
        }

        return device.Ipv4Address;
    }
}
