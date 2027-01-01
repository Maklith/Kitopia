using System.IO.Pipelines;
using System.Net;
using Kitopia.Feature.DeviceCommunication;
using Kitopia.Feature.DeviceCommunication.Application;
using Kitopia.Feature.DeviceCommunication.Codecs;
using Kitopia.Feature.DeviceCommunication.Discovery;
using Kitopia.Feature.DeviceCommunication.Messages.Chat;
using Kitopia.Feature.DeviceCommunication.Protocol;
using Kitopia.Feature.DeviceCommunication.Sessions;
using Kitopia.Feature.DeviceCommunication.Transport;
using ObservableCollections;

namespace KitopiaTest.DeviceCommunication;

[TestClass]
public sealed class SharedMessageAppServiceTests
{
    [TestMethod]
    public async Task ReceiveAsync_ChatOpenedAfterProgressBurst_PreservesEventsWithoutBlockingProducer()
    {
        using var discovery = new FakeDeviceDiscoveryService();
        var incoming = new IncomingMessageBuffer();
        var service = new MessageAppService(new MessageCodecRegistry(),
            new DeviceTransportService(new RecordingLocalDataListener(), discovery), incoming,
            new FileTransferSessionStore());
        var transferId = Guid.NewGuid();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var expected = Enumerable.Range(1, 32).Select(bytes => new FileTransferUpdatedEvent(
            "peer-1", transferId, FileTransferDirection.Download, FileTransferStatus.InProgress,
            "archive.zip", bytes, 32, null, DateTimeOffset.UtcNow)).ToList();
        expected.Add(expected[^1] with { Status = FileTransferStatus.Completed });

        // No chat consumer exists until all progress and completion events have been published.
        foreach (var message in expected)
        {
            await incoming.PublishEventAsync(message, cancellation.Token);
        }

        await using var events = service.ReceiveAsync(cancellation.Token).GetAsyncEnumerator();
        foreach (var message in expected)
        {
            Assert.IsTrue(await events.MoveNextAsync());
            Assert.AreEqual(message, events.Current);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AcceptAsync_RegistersLocalPathOrProviderStream(bool local)
    {
        var listener = new RecordingLocalDataListener();
        using var discovery = new FakeDeviceDiscoveryService();
        discovery.AddDevice(new DiscoveredDevice
        {
            Id = "peer-1",
            Ipv4Address = IPAddress.Loopback,
            TcpPort = 45000
        });

        using var sessionStore = new FileTransferSessionStore();
        var incoming = new IncomingMessageBuffer();
        var service = new MessageAppService(
            new MessageCodecRegistry(),
            new DeviceTransportService(listener, discovery),
            incoming,
            sessionStore);
        var transferId = Guid.NewGuid();
        await using var target = new MemoryStream();

        await incoming.PublishAsync(new FileOfferChatMessage("peer-1", transferId, "shared.bin", 4,
            "application/octet-stream"));
        using var receiveCancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using (var received = service.ReceiveAsync(receiveCancellation.Token).GetAsyncEnumerator())
        {
            Assert.IsTrue(await received.MoveNextAsync());
        }

        var saveTarget = local
            ? ChatFileSaveTarget.FromLocalPath(Path.Combine(Path.GetTempPath(), "shared.bin")) with { DisplayPath = "shared.bin" }
            : new ChatFileSaveTarget("content://kitopia/shared.bin", null, _ => new ValueTask<Stream>(target));
        await saveTarget.AcceptAsync(service, "peer-1", transferId, receiveCancellation.Token);

        Assert.IsTrue(sessionStore.TryGet(transferId, out var session));
        Assert.AreEqual(saveTarget.LocalPath ?? saveTarget.DisplayPath, session.SavePath);
        Assert.AreEqual(4, session.SizeBytes);
        Assert.IsTrue(session.IsIncoming);
        if (local)
        {
            Assert.IsNull(session.OpenWriteStreamAsync, "Local files must use the staged commit path.");
        }
        else
        {
            Assert.IsNotNull(session.OpenWriteStreamAsync);
            Assert.AreSame(target, await session.OpenWriteStreamAsync(CancellationToken.None));
        }
        Assert.AreEqual(2, listener.SendCount);
        await using var acceptedEvents = service.ReceiveAsync(receiveCancellation.Token).GetAsyncEnumerator();
        Assert.IsTrue(await acceptedEvents.MoveNextAsync());
        var accepted = (FileTransferUpdatedEvent)acceptedEvents.Current;
        Assert.AreEqual(FileTransferStatus.Accepted, accepted.Status);
        Assert.AreEqual(FileTransferDirection.Download, accepted.Direction);
        Assert.AreEqual(saveTarget.LocalPath, accepted.LocalFilePath);
    }

    [TestMethod]
    [DataRow(FileTransferStatus.Accepted)]
    [DataRow(FileTransferStatus.Rejected)]
    [DataRow(FileTransferStatus.Cancelled)]
    public async Task LocalFileDecision_PublishesDownloadStateForChat(FileTransferStatus status)
    {
        var listener = new RecordingLocalDataListener();
        using var discovery = new FakeDeviceDiscoveryService();
        discovery.AddDevice(new DiscoveredDevice { Id = "peer-1", Ipv4Address = IPAddress.Loopback, TcpPort = 45000 });
        var store = new FileTransferSessionStore();
        var transferId = Guid.NewGuid();
        store.TryAdd(new FileTransferSession
        {
            ConversationId = "peer-1", TransferId = transferId, FileName = "archive.zip", SizeBytes = 100,
            IsIncoming = true, State = FileTransferState.Offered
        });
        var service = new MessageAppService(new MessageCodecRegistry(), new DeviceTransportService(listener, discovery),
            new IncomingMessageBuffer(), store);
        var path = Path.Combine(Path.GetTempPath(), "received.zip");
        switch (status)
        {
            case FileTransferStatus.Accepted:
                await service.AcceptFileAsync("peer-1", transferId, path);
                break;
            case FileTransferStatus.Rejected:
                await service.RejectFileAsync("peer-1", transferId, "rejected_by_user");
                break;
            case FileTransferStatus.Cancelled:
                await service.CancelTransferAsync("peer-1", transferId, "user_cancelled");
                break;
        }
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var events = service.ReceiveAsync(cancellation.Token).GetAsyncEnumerator();
        Assert.IsTrue(await events.MoveNextAsync());
        var message = (FileTransferUpdatedEvent)events.Current;
        Assert.AreEqual(status, message.Status);
        Assert.AreEqual(FileTransferDirection.Download, message.Direction);
        Assert.AreEqual(transferId, message.TransferId);
        Assert.AreEqual("peer-1", message.ConversationId);
        if (status == FileTransferStatus.Accepted) Assert.AreEqual(path, message.LocalFilePath);
        Assert.AreEqual(1, listener.SendCount);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task SendAttachmentAsync_ResumesAtConfirmedOffsetOnNewEndpointWithoutDuplicateDelivery(bool image, bool silent)
    {
        using var discovery = new FakeDeviceDiscoveryService();
        var peer = new DiscoveredDevice { Id = "receiver", Ipv4Address = IPAddress.Loopback, TcpPort = 45000 };
        discovery.AddDevice(peer);
        var receiverInbox = new IncomingMessageBuffer();
        using var receiverSessions = new FileTransferSessionStore();
        var codec = new MessageCodecRegistry();
        var dispatcher = new DeviceMessageDispatcher(codec, receiverInbox,
            new FileTransferPayloadHandler(receiverInbox, receiverSessions));
        var listener = new InterruptedAttachmentListener(new ProtocolSession(dispatcher.DispatchAsync,
            dispatcher.DispatchAttachmentAsync), peer);
        var time = new ExchangeClock();
        if (silent) listener.OnDropReply = token =>
        {
            time.ExpireExchange();
            return Task.Delay(Timeout.InfiniteTimeSpan, token);
        };
        var senderInbox = new IncomingMessageBuffer();
        var sender = new MessageAppService(codec, new DeviceTransportService(listener, discovery, timeProvider: time), senderInbox,
            new FileTransferSessionStore());
        var transferId = Guid.NewGuid();
        var bytes = new byte[] { 1, 2, 3, 4, 5, 6 };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var source = new MemoryStream(bytes);
        await using var target = new MemoryStream();
        listener.OnLegacySend = async token =>
        {
            // The offer and accept remain on the old control protocol. The target represents a mobile content provider.
            Assert.IsTrue(receiverSessions.TryAdd(new FileTransferSession
            {
                ConversationId = "sender", TransferId = transferId, FileName = "share.bin", SizeBytes = bytes.Length,
                IsIncoming = true, State = FileTransferState.Offered
            }));
            Assert.IsTrue(receiverSessions.TryAccept(transferId, "sender", "content://kitopia/share.bin", _ =>
            {
                listener.TargetOpenCount++;
                return ValueTask.FromResult<Stream>(target);
            }));
            await senderInbox.PublishAsync(new FileOfferReceivedChatMessage("receiver", transferId), token);
            await senderInbox.PublishAsync(new FileAcceptChatMessage("receiver", transferId), token);
        };

        if (image)
        {
            await sender.SendImageChatAsync("receiver", new ImageChatMessage("receiver", transferId, bytes.Length,
                "image/png", true), source, deadline.Token);
        }
        else
        {
            await sender.SendFileChatAsync("receiver", new FileChatMessage("receiver", transferId, "share.bin",
                bytes.Length), source, deadline.Token);
        }

        CollectionAssert.AreEqual(new[] { 45000, 45001 }, listener.PayloadPorts);
        CollectionAssert.AreEqual(new long[] { 0, 2 }, listener.PayloadOffsets);
        await using var events = receiverInbox.ReceiveAsync(deadline.Token).GetAsyncEnumerator();
        Assert.IsTrue(await events.MoveNextAsync());
        if (image)
        {
            var message = (ChatMessageReceivedEvent)events.Current;
            Assert.AreEqual(transferId, ((ImageChatMessage)message.Message).TransferId);
            CollectionAssert.AreEqual(bytes, message.PayloadBytes);
        }
        else
        {
            Assert.AreEqual(FileTransferStatus.InProgress, ((FileTransferUpdatedEvent)events.Current).Status);
            Assert.IsTrue(await events.MoveNextAsync());
            Assert.AreEqual(FileTransferStatus.Completed, ((FileTransferUpdatedEvent)events.Current).Status);
            Assert.AreEqual(1, listener.TargetOpenCount);
            CollectionAssert.AreEqual(bytes, target.ToArray());
        }
        Assert.AreEqual(1, listener.CompletedWithoutReplyCount);
        Assert.AreEqual(1, listener.RecoveredCompletionCount);
        Assert.IsTrue(receiverSessions.TryRemove(transferId, out _));
    }

    [TestMethod]
    [DataRow(3)]
    [DataRow(512)]
    public async Task SendImage_EachReadRenewsExchangeButNotUnconfirmedRetryWindow(int size)
    {
        using var discovery = new FakeDeviceDiscoveryService();
        var peer = new DiscoveredDevice { Id = "receiver", Ipv4Address = IPAddress.Loopback, TcpPort = 45000 };
        discovery.AddDevice(peer);
        var time = new ExchangeClock();
        var listener = new InterruptedAttachmentListener(new ProtocolSession((_, _, _) => ValueTask.CompletedTask,
            (_, _, _, _) => ValueTask.FromResult(0L)), peer)
        {
            FailWithoutProgress = true,
            OnDropReply = _ => { time.Advance(TimeSpan.FromSeconds(60)); return Task.CompletedTask; }
        };
        using var sessions = new FileTransferSessionStore();
        var sender = new MessageAppService(new MessageCodecRegistry(),
            new DeviceTransportService(listener, discovery, timeProvider: time), new IncomingMessageBuffer(), sessions);
        using var source = new SingleByteReadStream(size);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await Assert.ThrowsExactlyAsync<TimeoutException>(() => sender.SendImageChatAsync(peer.Id,
            new ImageChatMessage(peer.Id, Guid.NewGuid(), size, "image/png", true), source, deadline.Token).AsTask());
        CollectionAssert.AreEqual(new long[] { 0, 0 }, listener.PayloadOffsets);
        Assert.AreEqual((long)size, source.Position);
        Assert.AreEqual(size * 2, time.Renewals, "Each positive read, even below 1%, must renew the exchange; EOF must not.");
    }

    [TestMethod]
    public async Task ReceiveAsync_CancelledOfferReceipt_DoesNotBlockFollowingMessages()
    {
        using var discovery = new FakeDeviceDiscoveryService();
        var peer = new DiscoveredDevice { Id = "receiver", Ipv4Address = IPAddress.Loopback, TcpPort = 45000 };
        discovery.AddDevice(peer);
        using var store = new FileTransferSessionStore();
        var inbox = new IncomingMessageBuffer();
        CancellationToken receiptToken = default;
        var listener = new InterruptedAttachmentListener(new ProtocolSession((_, _, _) => ValueTask.CompletedTask), peer)
        {
            OnLegacySend = token =>
            {
                receiptToken = token;
                return Task.FromException(new OperationCanceledException(token));
            }
        };
        var service = new MessageAppService(new MessageCodecRegistry(), new DeviceTransportService(listener, discovery),
            inbox, store);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await inbox.PublishAsync(new FileOfferChatMessage(peer.Id, Guid.NewGuid(), "share.bin", 1,
            "application/octet-stream"), deadline.Token);
        var text = new TextChatMessage(peer.Id, "next");
        await inbox.PublishAsync(text, deadline.Token);

        await using var events = service.ReceiveAsync(deadline.Token).GetAsyncEnumerator();
        Assert.IsTrue(await events.MoveNextAsync());
        Assert.AreEqual(FileTransferStatus.WaitingForAccept, ((FileTransferUpdatedEvent)events.Current).Status);
        Assert.IsTrue(receiptToken.CanBeCanceled);
        Assert.IsTrue(await events.MoveNextAsync());
        Assert.AreEqual(text, ((ChatMessageReceivedEvent)events.Current).Message);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SendFile_ReceiptWithoutDecision_ExpiresOrStopsWhenStoreIsDisposed(bool dispose)
    {
        using var discovery = new FakeDeviceDiscoveryService();
        var peer = new DiscoveredDevice { Id = "receiver", Ipv4Address = IPAddress.Loopback, TcpPort = 45000 };
        discovery.AddDevice(peer);
        using var store = new FileTransferSessionStore();
        var clock = new ExchangeClock();
        var inbox = new IncomingMessageBuffer(clock);
        var transferId = Guid.NewGuid();
        var listener = new InterruptedAttachmentListener(new ProtocolSession((_, _, _) => ValueTask.CompletedTask), peer)
        {
            OnLegacySend = token => inbox.PublishAsync(new FileOfferReceivedChatMessage(peer.Id, transferId), token).AsTask()
        };
        var sender = new MessageAppService(new MessageCodecRegistry(), new DeviceTransportService(listener, discovery),
            inbox, store);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var source = new MemoryStream([42]);
        var send = sender.SendFileChatAsync(peer.Id, new FileChatMessage(peer.Id, transferId, "share.bin", 1), source).AsTask();
        await using var events = sender.ReceiveAsync(deadline.Token).GetAsyncEnumerator();
        Assert.IsTrue(await events.MoveNextAsync());
        Assert.AreEqual(FileTransferStatus.Delivered, ((FileTransferUpdatedEvent)events.Current).Status);
        Assert.AreEqual(TimeSpan.FromMinutes(10), await clock.FirstTimer.Task.WaitAsync(deadline.Token));
        Assert.IsFalse(send.IsCompleted);
        if (dispose)
        {
            store.Dispose();
            await Assert.ThrowsAsync<OperationCanceledException>(() => send.WaitAsync(deadline.Token));
            Assert.IsTrue(send.IsCanceled);
        }
        else
        {
            clock.ExpireExchange();
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => send.WaitAsync(deadline.Token));
            Assert.IsTrue(await events.MoveNextAsync());
            var timeout = (FileTransferUpdatedEvent)events.Current;
            Assert.AreEqual(FileTransferStatus.Timeout, timeout.Status);
            Assert.AreEqual("timeout", timeout.Reason);
        }
        Assert.IsFalse(store.TryGet(transferId, out _));
        Assert.AreEqual(0L, source.Position);
    }

    [TestMethod]
    public async Task SendFile_DisposeDuringPayloadExchange_CancelsActiveUpload()
    {
        using var discovery = new FakeDeviceDiscoveryService();
        var peer = new DiscoveredDevice { Id = "receiver", Ipv4Address = IPAddress.Loopback, TcpPort = 45000 };
        discovery.AddDevice(peer);
        using var store = new FileTransferSessionStore();
        var inbox = new IncomingMessageBuffer();
        var transferId = Guid.NewGuid();
        var listener = new InterruptedAttachmentListener(new ProtocolSession((_, _, _) => ValueTask.CompletedTask,
            (_, _, _, _) => ValueTask.FromResult(0L)), peer)
        {
            OnLegacySend = async token =>
            {
                await inbox.PublishAsync(new FileOfferReceivedChatMessage(peer.Id, transferId), token);
                await inbox.PublishAsync(new FileAcceptChatMessage(peer.Id, transferId), token);
            },
            FailWithoutProgress = true,
            OnDropReply = token =>
            {
                store.Dispose();
                return Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
        };
        var sender = new MessageAppService(new MessageCodecRegistry(), new DeviceTransportService(listener, discovery),
            inbox, store);
        using var source = new MemoryStream([42]);
        var send = sender.SendFileChatAsync(peer.Id, new FileChatMessage(peer.Id, transferId, "share.bin", 1), source).AsTask();
        await Assert.ThrowsAsync<OperationCanceledException>(() => send.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.AreEqual(1, listener.PayloadPorts.Count);
        Assert.IsFalse(store.TryGet(transferId, out _));
        Assert.IsTrue(source.CanRead);
    }

    [TestMethod]
    public async Task SendFile_StopsWaitingWhenIntendedPeerCancels()
    {
        using var discovery = new FakeDeviceDiscoveryService();
        var peer = new DiscoveredDevice { Id = "receiver", Ipv4Address = IPAddress.Loopback, TcpPort = 45000 };
        discovery.AddDevice(peer);
        using var store = new FileTransferSessionStore();
        var inbox = new IncomingMessageBuffer();
        var listener = new InterruptedAttachmentListener(new ProtocolSession((_, _, _) => ValueTask.CompletedTask), peer);
        var transferId = Guid.NewGuid();
        listener.OnLegacySend = token => inbox.PublishAsync(new FileOfferReceivedChatMessage(peer.Id, transferId), token).AsTask();
        var sender = new MessageAppService(new MessageCodecRegistry(), new DeviceTransportService(listener, discovery),
            inbox, store);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var source = new MemoryStream([42]);
        var send = sender.SendFileChatAsync(peer.Id, new FileChatMessage(peer.Id, transferId, "share.bin", 1), source).AsTask();
        await using var events = sender.ReceiveAsync(deadline.Token).GetAsyncEnumerator();
        Assert.IsTrue(await events.MoveNextAsync());
        Assert.AreEqual(FileTransferStatus.Delivered, ((FileTransferUpdatedEvent)events.Current).Status);
        await inbox.PublishAsync(new FileCancelChatMessage("wrong-peer", transferId, "cancelled"), deadline.Token);
        Assert.IsTrue(await events.MoveNextAsync());
        Assert.IsFalse(send.IsCompleted);
        await inbox.PublishAsync(new FileCancelChatMessage(peer.Id, transferId, "cancelled"), deadline.Token);
        await Assert.ThrowsAsync<OperationCanceledException>(() => send.WaitAsync(deadline.Token));
        Assert.IsTrue(send.IsCanceled);
        Assert.IsFalse(store.TryGet(transferId, out _));
        Assert.AreEqual(0, listener.PayloadPorts.Count);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SendAttachment_WithBluetoothOnlyPeer_DoesNotTryTcpOrQueueAStaleSend(bool image)
    {
        using var discovery = new FakeDeviceDiscoveryService();
        discovery.AddDevice(new DiscoveredDevice { Id = "peer", HasBluetooth = true });
        var listener = new RecordingLocalDataListener();
        var sender = new MessageAppService(new MessageCodecRegistry(), new DeviceTransportService(listener, discovery),
            new IncomingMessageBuffer(), new FileTransferSessionStore());
        await using var source = new MemoryStream([1]);
        var id = Guid.NewGuid();
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => image
            ? sender.SendImageChatAsync("peer", new ImageChatMessage("peer", id, 1, "image/png", true), source).AsTask()
            : sender.SendFileChatAsync("peer", new FileChatMessage("peer", id, "share.bin", 1), source).AsTask());
        Assert.AreEqual(0, listener.SendCount);
        Assert.AreEqual(0L, source.Position);
    }

    private sealed class InterruptedAttachmentListener(ProtocolSession receiver, DiscoveredDevice peer) : ILocalDataListener
    {
        public List<int> PayloadPorts { get; } = [];
        public List<long> PayloadOffsets { get; } = [];
        public Func<CancellationToken, Task>? OnLegacySend { get; set; }
        public Func<CancellationToken, Task>? OnDropReply { get; set; }
        public bool FailWithoutProgress { get; init; }
        public int TargetOpenCount { get; set; }
        public int CompletedWithoutReplyCount { get; private set; }
        public int RecoveredCompletionCount { get; private set; }
        public int TcpPort => 0;
        public Task StartListeningAsync(CancellationToken token = default) => Task.CompletedTask;
        public Task StopListeningAsync() => Task.CompletedTask;

        public Task SendAsync(LocalDataTransportProtocol protocol, PipeReader payloadReader, IPEndPoint remoteEndPoint,
            string? remoteIdentityPublicKey = null, CancellationToken token = default) => OnLegacySend!(token);

        public async Task<long?> ExchangeAttachmentAsync(PipeReader request, IPEndPoint remoteEndPoint,
            string remoteIdentityPublicKey, CancellationToken token)
        {
            Assert.AreEqual("receiver", remoteIdentityPublicKey);
            using var frame = new MemoryStream();
            await request.CopyToAsync(frame, token);
            frame.Position = 0;
            var headerBytes = new byte[ProtocolFrame.HeaderLength];
            await frame.ReadExactlyAsync(headerBytes, token);
            var header = ProtocolFrame.ReadHeader(headerBytes);
            var envelope = new byte[header.EnvelopeLength];
            await frame.ReadExactlyAsync(envelope, token);
            var sequence = System.Text.Json.JsonSerializer.Deserialize<DataEnvelope>(envelope)!.Sequence;
            if (header.PayloadLength > 0)
            {
                PayloadPorts.Add(remoteEndPoint.Port);
                PayloadOffsets.Add(sequence);
                if (FailWithoutProgress)
                {
                    await OnDropReply!(token);
                    throw new IOException("No bytes acknowledged");
                }
                if (PayloadPorts.Count == 1) frame.SetLength(frame.Position + 2);
            }
            frame.Position = 0;
            var reader = PipeReader.Create(frame, new StreamPipeReaderOptions(bufferSize: 1, minimumReadSize: 1));
            long? reply = null;
            try
            {
                await receiver.HandleAsync(reader, "sender", token, replyAsync: (value, _) =>
                {
                    reply = value;
                    return ValueTask.CompletedTask;
                });
            }
            finally
            {
                await reader.CompleteAsync();
            }
            if (header.PayloadLength > 0)
            {
                if (PayloadPorts.Count == 1)
                {
                    Assert.AreEqual(2L, reply);
                    peer.Ipv4Address = IPAddress.Parse("127.0.0.2");
                    peer.TcpPort = 45001;
                }
                else
                {
                    Assert.AreEqual(-3L, reply);
                    Assert.AreEqual(IPAddress.Parse("127.0.0.2"), remoteEndPoint.Address);
                    CompletedWithoutReplyCount++;
                }
                if (OnDropReply is not null) await OnDropReply(token);
                throw new IOException("Connection lost before receipt");
            }
            if (CompletedWithoutReplyCount > 0) RecoveredCompletionCount++;
            return reply;
        }
    }

    private sealed class SingleByteReadStream(int size) : MemoryStream(new byte[size])
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(1, buffer.Length)], cancellationToken);
    }

    private sealed class ExchangeClock : TimeProvider
    {
        public int Renewals { get; private set; }
        private long _ticks;
        private ExchangeTimer? _current;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(TimeSpan elapsed) => _ticks += elapsed.Ticks;
        public void ExpireExchange() => _current!.Fire();
        public TaskCompletionSource<TimeSpan> FirstTimer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _current = new ExchangeTimer(this, callback, state);
            FirstTimer.TrySetResult(dueTime);
            return _current;
        }

        private sealed class ExchangeTimer(ExchangeClock clock, TimerCallback callback, object? state) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                clock.Renewals++;
                return true;
            }
            public void Fire() => callback(state);
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class FakeDeviceDiscoveryService : IDeviceDiscoveryService
    {
        private readonly ObservableList<DiscoveredDevice> _devicesSource = [];
        private readonly ISynchronizedView<DiscoveredDevice, DiscoveredDevice> _devicesView;

        public FakeDeviceDiscoveryService()
        {
            _devicesView = _devicesSource.CreateView(device => device);
            Devices = _devicesView.ToNotifyCollectionChanged();
        }

        public NotifyCollectionChangedSynchronizedViewList<DiscoveredDevice> Devices { get; }

        public Task StartAsync(CancellationToken token) => Task.CompletedTask;

        public Task StopAsync() => Task.CompletedTask;

        public void AddDevice(DiscoveredDevice device)
        {
            _devicesSource.Add(device);
        }

        public void Dispose()
        {
            Devices.Dispose();
            _devicesView.Dispose();
        }
    }

    private sealed class RecordingLocalDataListener : ILocalDataListener
    {
        public int TcpPort => 0;
        public int SendCount { get; private set; }

        public Task StartListeningAsync(CancellationToken token = default) => Task.CompletedTask;

        public Task StopListeningAsync() => Task.CompletedTask;

        public async Task SendAsync(
            LocalDataTransportProtocol protocol,
            PipeReader payloadReader,
            IPEndPoint remoteEndPoint,
            string? remoteIdentityPublicKey = null,
            CancellationToken token = default)
        {
            while (true)
            {
                var result = await payloadReader.ReadAsync(token);
                payloadReader.AdvanceTo(result.Buffer.End);
                if (result.IsCompleted)
                {
                    break;
                }
            }

            SendCount++;
        }
    }
}
