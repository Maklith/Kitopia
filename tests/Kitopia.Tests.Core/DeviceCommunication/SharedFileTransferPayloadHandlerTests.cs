using System.IO.Pipelines;
using Kitopia.Feature.DeviceCommunication;
using Kitopia.Feature.DeviceCommunication.Application;
using Kitopia.Feature.DeviceCommunication.Codecs;
using Kitopia.Feature.DeviceCommunication.Messages.Chat;
using Kitopia.Feature.DeviceCommunication.Protocol;
using Kitopia.Feature.DeviceCommunication.Sessions;

namespace KitopiaTest.DeviceCommunication;

[TestClass]
public sealed class SharedFileTransferPayloadHandlerTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void OfferWithoutPayload_ReservationExpiresWithoutAnotherRequest(bool accept)
    {
        var time = new TestTimeProvider();
        var sink = new RecordingSink();
        using var store = new FileTransferSessionStore(sink, time);
        var id = Guid.NewGuid();
        Assert.IsTrue(store.TryAdd(new FileTransferSession
        {
            ConversationId = "peer", TransferId = id, FileName = "archive.zip", SizeBytes = 4,
            IsIncoming = true, State = FileTransferState.Offered
        }));
        var expiredOffer = time.CurrentCallback;
        if (accept)
        {
            Assert.IsTrue(store.TryAccept(id, "peer", "content://archive", _ => throw new AssertFailedException()));
            expiredOffer(); // Already queued when the user accepted the offer.
            Assert.IsTrue(store.TryGet(id, out _));
            Assert.AreEqual(TimeSpan.FromMinutes(2), time.CurrentDueTime);
        }
        time.Advance(time.CurrentDueTime);
        time.FireCurrentTimer();
        Assert.IsFalse(store.TryGet(id, out _));
        Assert.AreEqual(FileTransferStatus.Timeout, ((FileTransferUpdatedEvent)sink.Events.Single()).Status);
    }

    [TestMethod]
    public void IncomingPayload_TakesOverAcceptedReservationUntilReceiveFinishes()
    {
        var time = new TestTimeProvider();
        var sink = new RecordingSink();
        using var store = new FileTransferSessionStore(sink, time);
        var id = Guid.NewGuid();
        Assert.IsTrue(store.TryAdd(new FileTransferSession
        {
            ConversationId = "peer", TransferId = id, FileName = "archive.zip", SizeBytes = 4,
            IsIncoming = true, State = FileTransferState.Offered
        }));
        Assert.IsTrue(store.TryAccept(id, "peer", "archive.zip", null));
        Assert.IsTrue(store.TryBeginReceive(id, "peer", 4, out _, out var token));
        time.FireCurrentTimer();
        Assert.IsTrue(store.TryGet(id, out _));
        Assert.IsFalse(token.IsCancellationRequested);
        Assert.HasCount(0, sink.Events);
        Assert.IsTrue(store.TryRemove(id, out _));
    }

    [TestMethod]
    public async Task SaveAs_OnlyCommitsCompleteCopiesAndCleansPartialFiles()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, new string('a', 218) + ".bin");
            await File.WriteAllTextAsync(path, "original");
            var target = ChatFileSaveTarget.FromLocalPath(path);
            using var source = new InterruptedCopy();
            await Assert.ThrowsExactlyAsync<IOException>(() => target.CopyFromAsync(source));
            Assert.AreEqual("original", await File.ReadAllTextAsync(path));
            Assert.HasCount(1, directory.GetFiles());

            await target.CopyFromAsync(new MemoryStream([1, 2, 3]));
            CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, await File.ReadAllBytesAsync(path));
            Assert.HasCount(1, directory.GetFiles());
        }
        finally { directory.Delete(true); }
    }

    private sealed class InterruptedCopy : MemoryStream
    {
        public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
        {
            await destination.WriteAsync(new byte[] { 1 }, cancellationToken);
            throw new IOException("Interrupted after the first byte");
        }
    }

    [TestMethod]
    public async Task SaveAs_StreamProviderTruncatesAndRewindsExistingContent()
    {
        var output = new MemoryStream(new byte[10]) { Position = 3 };
        var target = new ChatFileSaveTarget("content://documents/file", null, _ => ValueTask.FromResult<Stream>(output));
        await target.CopyFromAsync(new MemoryStream([4, 5]));
        CollectionAssert.AreEqual(new byte[] { 4, 5 }, output.ToArray());
    }

    [TestMethod]
    public async Task HandleAsync_AcceptedSession_SavesFileAndPublishesCompleted()
    {
        var sink = new RecordingSink();
        var store = new FileTransferSessionStore();
        var handler = new FileTransferPayloadHandler(sink, store);
        var transferId = Guid.NewGuid();
        var tempFile = Path.Combine(Path.GetTempPath(), $"kitopia-shared-{transferId:D}.bin");
        var payloadBytes = new byte[] { 1, 2, 3, 4 };

        store.TryAdd(new FileTransferSession
        {
            ConversationId = "peer-1",
            TransferId = transferId,
            FileName = "shared.bin",
            SizeBytes = payloadBytes.Length,
            IsIncoming = true,
            State = FileTransferState.Accepted,
            SavePath = tempFile
        });

        try
        {
            await handler.HandleAsync(
                new FileChatMessage("peer-1", transferId, "shared.bin", payloadBytes.Length),
                PipeReader.Create(new MemoryStream(payloadBytes)),
                CancellationToken.None);

            Assert.IsTrue(File.Exists(tempFile));
            CollectionAssert.AreEqual(payloadBytes, await File.ReadAllBytesAsync(tempFile));
            Assert.IsFalse(store.TryGet(transferId, out _));

            var completed = sink.Events.OfType<FileTransferUpdatedEvent>()
                .FirstOrDefault(evt => evt.Status == FileTransferStatus.Completed);
            Assert.IsNotNull(completed);
            Assert.AreEqual(FileTransferDirection.Download, completed.Direction);
            Assert.AreEqual(tempFile, completed.LocalFilePath);
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                File.Delete(tempFile);
            }
        }
    }

    [TestMethod]
    public async Task HandleAsync_AcceptedSessionWithWriteStream_SavesPayloadDirectly()
    {
        var sink = new RecordingSink();
        var store = new FileTransferSessionStore();
        var handler = new FileTransferPayloadHandler(sink, store);
        var transferId = Guid.NewGuid();
        var payloadBytes = new byte[] { 5, 6, 7, 8 };
        await using var target = new MemoryStream();

        store.TryAdd(new FileTransferSession
        {
            ConversationId = "peer-1",
            TransferId = transferId,
            FileName = "shared.bin",
            SizeBytes = payloadBytes.Length,
            IsIncoming = true,
            State = FileTransferState.Accepted,
            SavePath = "content://kitopia/shared.bin",
            OpenWriteStreamAsync = _ => new ValueTask<Stream>(target)
        });

        await handler.HandleAsync(
            new FileChatMessage("peer-1", transferId, "shared.bin", payloadBytes.Length),
            PipeReader.Create(new MemoryStream(payloadBytes)),
            CancellationToken.None);

        CollectionAssert.AreEqual(payloadBytes, target.ToArray());
        var completed = sink.Events.OfType<FileTransferUpdatedEvent>()
            .FirstOrDefault(evt => evt.Status == FileTransferStatus.Completed);
        Assert.IsNotNull(completed);
        Assert.AreEqual(payloadBytes.LongLength, completed.BytesTransferred);
        Assert.IsNull(completed.LocalFilePath);
    }

    [TestMethod]
    public async Task HandleAsync_TargetTruncationFails_DisposesTargetWithoutConsumingPayload()
    {
        var sink = new RecordingSink();
        using var store = new FileTransferSessionStore();
        var handler = new FileTransferPayloadHandler(sink, store);
        var id = Guid.NewGuid();
        using var target = new MemoryStream([9], writable: false);
        Assert.IsTrue(store.TryAdd(new FileTransferSession
        {
            ConversationId = "peer", TransferId = id, FileName = "file.bin", SizeBytes = 1,
            IsIncoming = true, State = FileTransferState.Accepted,
            OpenWriteStreamAsync = _ => ValueTask.FromResult<Stream>(target)
        }));
        var payload = PipeReader.Create(new MemoryStream([1]));
        try
        {
            await Assert.ThrowsExactlyAsync<NotSupportedException>(() => handler.HandleAsync(
                new FileChatMessage("peer", id, "file.bin", 1), payload, CancellationToken.None).AsTask());
            Assert.IsFalse(target.CanRead);
            Assert.IsFalse(store.TryGet(id, out _));
            Assert.AreEqual(FileTransferStatus.Failed, ((FileTransferUpdatedEvent)sink.Events.Single()).Status);
            var remaining = await payload.ReadAsync();
            Assert.AreEqual(1L, remaining.Buffer.Length);
            payload.AdvanceTo(remaining.Buffer.End);
        }
        finally { await payload.CompleteAsync(); }
    }

    [TestMethod]
    public async Task HandleAsync_MissingAcceptedSession_RejectsPayloadAndPublishesFailed()
    {
        var sink = new RecordingSink();
        var handler = new FileTransferPayloadHandler(sink, new FileTransferSessionStore());

        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await handler.HandleAsync(
            new FileChatMessage("peer-1", Guid.NewGuid(), "shared.bin", 4),
            PipeReader.Create(new MemoryStream(new byte[] { 1, 2, 3, 4 })),
            CancellationToken.None));

        var failed = sink.Events.OfType<FileTransferUpdatedEvent>()
            .FirstOrDefault(evt => evt.Status == FileTransferStatus.Failed);
        Assert.IsNotNull(failed);
        Assert.AreEqual("invalid_accept_session", failed.Reason);
    }

    [TestMethod]
    public async Task HandleAsync_WrongPeer_DoesNotOpenAcceptedTarget()
    {
        var sink = new RecordingSink();
        var store = new FileTransferSessionStore();
        var transferId = Guid.NewGuid();
        var opened = false;
        store.TryAdd(new FileTransferSession
        {
            ConversationId = "peer-1",
            TransferId = transferId,
            FileName = "shared.bin",
            SizeBytes = 4,
            IsIncoming = true,
            State = FileTransferState.Accepted,
            OpenWriteStreamAsync = _ =>
            {
                opened = true;
                return new ValueTask<Stream>(new MemoryStream());
            }
        });

        var handler = new FileTransferPayloadHandler(sink, store);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await handler.HandleAsync(
            new FileChatMessage("peer-2", transferId, "shared.bin", 4),
            PipeReader.Create(new MemoryStream(new byte[] { 1, 2, 3, 4 })),
            CancellationToken.None));

        Assert.IsFalse(opened);
        Assert.IsTrue(store.TryGet(transferId, out _));
    }

    [TestMethod]
    public async Task HandleAsync_ExceedsAcceptedSize_FailsBeforeWritingExtraBytes()
    {
        var sink = new RecordingSink();
        var store = new FileTransferSessionStore();
        var transferId = Guid.NewGuid();
        await using var target = new MemoryStream();
        store.TryAdd(new FileTransferSession
        {
            ConversationId = "peer-1",
            TransferId = transferId,
            FileName = "shared.bin",
            SizeBytes = 4,
            IsIncoming = true,
            State = FileTransferState.Accepted,
            OpenWriteStreamAsync = _ => new ValueTask<Stream>(target)
        });

        var handler = new FileTransferPayloadHandler(sink, store);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await handler.HandleAsync(
            new FileChatMessage("peer-1", transferId, "shared.bin", 4),
            PipeReader.Create(new MemoryStream(new byte[] { 1, 2, 3, 4, 5 })),
            CancellationToken.None));

        Assert.IsTrue(target.ToArray().Length <= 4);
        Assert.IsFalse(store.TryGet(transferId, out _));
        Assert.IsTrue(sink.Events.OfType<FileTransferUpdatedEvent>().Any(evt => evt.Status == FileTransferStatus.Failed));
    }

    [TestMethod]
    public async Task HandleAsync_ShortPayload_RemovesNewLocalTarget()
    {
        var sink = new RecordingSink();
        var store = new FileTransferSessionStore();
        var transferId = Guid.NewGuid();
        var directory = Directory.CreateTempSubdirectory();
        var path = Path.Combine(directory.FullName, "incomplete.bin");
        store.TryAdd(new FileTransferSession
        {
            ConversationId = "peer-1",
            TransferId = transferId,
            FileName = "shared.bin",
            SizeBytes = 4,
            IsIncoming = true,
            State = FileTransferState.Accepted,
            SavePath = path
        });

        try
        {
            var handler = new FileTransferPayloadHandler(sink, store);
            await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await handler.HandleAsync(
                new FileChatMessage("peer-1", transferId, "shared.bin", 4),
                PipeReader.Create(new MemoryStream(new byte[] { 1, 2, 3 })),
                CancellationToken.None));

            Assert.IsEmpty(directory.GetFiles());
            Assert.IsFalse(store.TryGet(transferId, out _));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [TestMethod]
    [DataRow(8)]
    [DataRow(214)]
    public async Task HandleAsync_ExistingLocalTarget_ReplacesOnlyAfterCompletePayload(int stemLength)
    {
        var sink = new RecordingSink();
        var store = new FileTransferSessionStore();
        var transferId = Guid.NewGuid();
        var directory = Directory.CreateTempSubdirectory();
        var path = Path.Combine(directory.FullName, new string('a', stemLength) + ".bin");
        var original = new byte[] { 9, 9, 9 };
        var replacement = new byte[] { 1, 2, 3, 4 };
        await File.WriteAllBytesAsync(path, original);
        store.TryAdd(new FileTransferSession
        {
            ConversationId = "peer-1",
            TransferId = transferId,
            FileName = "shared.bin",
            SizeBytes = replacement.Length,
            IsIncoming = true,
            State = FileTransferState.Accepted,
            SavePath = path
        });

        try
        {
            var handler = new FileTransferPayloadHandler(sink, store);
            await handler.HandleAsync(new FileChatMessage("peer-1", transferId, "shared.bin", replacement.Length),
                PipeReader.Create(new MemoryStream(replacement)), CancellationToken.None);

            CollectionAssert.AreEqual(replacement, await File.ReadAllBytesAsync(path));
            Assert.HasCount(1, directory.GetFiles());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [TestMethod]
    public async Task HandleAsync_ShortPayload_PreservesExistingLocalTarget()
    {
        var sink = new RecordingSink();
        var store = new FileTransferSessionStore();
        var transferId = Guid.NewGuid();
        var directory = Directory.CreateTempSubdirectory();
        var path = Path.Combine(directory.FullName, "existing.bin");
        var original = new byte[] { 9, 9, 9 };
        await File.WriteAllBytesAsync(path, original);
        store.TryAdd(new FileTransferSession
        {
            ConversationId = "peer-1",
            TransferId = transferId,
            FileName = "shared.bin",
            SizeBytes = 4,
            IsIncoming = true,
            State = FileTransferState.Accepted,
            SavePath = path
        });

        try
        {
            var handler = new FileTransferPayloadHandler(sink, store);
            await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await handler.HandleAsync(
                new FileChatMessage("peer-1", transferId, "shared.bin", 4),
                PipeReader.Create(new MemoryStream(new byte[] { 1, 2, 3 })),
                CancellationToken.None));

            CollectionAssert.AreEqual(original, await File.ReadAllBytesAsync(path));
            Assert.HasCount(1, directory.GetFiles());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [TestMethod]
    [DataRow(8)]
    [DataRow(214)]
    public async Task HandleAsync_CancelledReceive_PreservesExistingLocalTarget(int stemLength)
    {
        var sink = new RecordingSink();
        var store = new FileTransferSessionStore();
        var transferId = Guid.NewGuid();
        var directory = Directory.CreateTempSubdirectory();
        var path = Path.Combine(directory.FullName, new string('a', stemLength) + ".bin");
        var original = new byte[] { 9, 9, 9 };
        await File.WriteAllBytesAsync(path, original);
        store.TryAdd(new FileTransferSession
        {
            ConversationId = "peer-1",
            TransferId = transferId,
            FileName = "shared.bin",
            SizeBytes = 4,
            IsIncoming = true,
            State = FileTransferState.Accepted,
            SavePath = path
        });

        var pipe = new Pipe();
        using var cancellation = new CancellationTokenSource();
        try
        {
            var handler = new FileTransferPayloadHandler(sink, store);
            var receive = handler.HandleAsync(new FileChatMessage("peer-1", transferId, "shared.bin", 4),
                pipe.Reader, cancellation.Token).AsTask();
            Assert.HasCount(2, directory.GetFiles());

            cancellation.Cancel();
            try
            {
                await receive.WaitAsync(TimeSpan.FromSeconds(1));
                Assert.Fail("Cancelled receive should not complete successfully.");
            }
            catch (OperationCanceledException)
            {
            }

            CollectionAssert.AreEqual(original, await File.ReadAllBytesAsync(path));
            Assert.HasCount(1, directory.GetFiles());
        }
        finally
        {
            await pipe.Writer.CompleteAsync();
            await pipe.Reader.CompleteAsync();
            directory.Delete(recursive: true);
        }
    }

    [TestMethod]
    public async Task HandleAsync_ConcurrentPayload_DoesNotOpenTargetTwice()
    {
        var sink = new RecordingSink();
        var store = new FileTransferSessionStore();
        var transferId = Guid.NewGuid();
        var opened = 0;
        store.TryAdd(new FileTransferSession
        {
            ConversationId = "peer-1",
            TransferId = transferId,
            FileName = "shared.bin",
            SizeBytes = 4,
            IsIncoming = true,
            State = FileTransferState.Accepted,
            OpenWriteStreamAsync = _ =>
            {
                opened++;
                return new ValueTask<Stream>(new MemoryStream());
            }
        });

        var handler = new FileTransferPayloadHandler(sink, store);
        var pending = new Pipe();
        var first = handler.HandleAsync(
            new FileChatMessage("peer-1", transferId, "shared.bin", 4), pending.Reader, CancellationToken.None)
            .AsTask();

        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await handler.HandleAsync(
            new FileChatMessage("peer-1", transferId, "shared.bin", 4),
            PipeReader.Create(new MemoryStream(new byte[] { 1, 2, 3, 4 })),
            CancellationToken.None));

        await pending.Writer.WriteAsync(new byte[] { 1, 2, 3, 4 });
        await pending.Writer.CompleteAsync();
        await first;
        Assert.AreEqual(1, opened);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ResumableFile_ExpiryOrCancellationDeletesPartialAndPreservesExistingTarget(bool expire)
    {
        var time = new TestTimeProvider();
        var sink = new RecordingSink();
        using var store = new FileTransferSessionStore(sink, time);
        var codec = new MessageCodecRegistry();
        var dispatcher = new DeviceMessageDispatcher(codec, sink, new FileTransferPayloadHandler(sink, store));
        var id = Guid.NewGuid();
        var directory = Directory.CreateTempSubdirectory("kitopia-attachment-test-");
        var target = Path.Combine(directory.FullName, "existing.bin");
        var original = new byte[] { 9, 9 };
        await File.WriteAllBytesAsync(target, original);
        var file = new FileChatMessage("peer", id, "existing.bin", 4);
        Assert.IsTrue(store.TryAdd(new FileTransferSession
        {
            ConversationId = "peer", TransferId = id, FileName = "existing.bin", SizeBytes = 4,
            IsIncoming = true, State = FileTransferState.Offered
        }));
        Assert.IsTrue(store.TryAccept(id, "peer", target, null));
        Assert.IsTrue(codec.TryEncode(file, out var envelope));
        try
        {
            Assert.AreEqual(0L, store.GetAttachmentOffset(id, "peer", 4, isDirectImage: false));
            var prefix = PipeReader.Create(new MemoryStream(new byte[] { 1, 2 }));
            try
            {
                Assert.AreEqual(2L, await dispatcher.DispatchAttachmentAsync(envelope, prefix, 4, CancellationToken.None));
            }
            finally
            {
                await prefix.CompleteAsync();
            }

            Assert.IsTrue(store.GetAttachmentOffset(id, "different-peer", 4, isDirectImage: false) < 0);
            Assert.IsTrue(store.GetAttachmentOffset(id, "peer", 5, isDirectImage: false) < 0);
            Assert.AreEqual(2L, store.GetAttachmentOffset(id, "peer", 4, isDirectImage: false));
            Assert.AreEqual(2, directory.GetFiles().Length);
            CollectionAssert.AreEqual(original, await File.ReadAllBytesAsync(target));

            if (expire)
            {
                time.Advance(TimeSpan.FromSeconds(90));
                var retry = PipeReader.Create(Stream.Null);
                try
                {
                    Assert.AreEqual(2L, await dispatcher.DispatchAttachmentAsync(new DataEnvelope
                    {
                        Route = envelope.Route, Command = envelope.Command, ChannelId = envelope.ChannelId,
                        StreamType = envelope.StreamType, ContentType = envelope.ContentType, Metadata = envelope.Metadata,
                        Sequence = 2
                    }, retry, 2, CancellationToken.None));
                }
                finally { await retry.CompleteAsync(); }
                Assert.AreEqual(TimeSpan.FromSeconds(30), time.CurrentDueTime);
                time.FireCurrentTimer();
                Assert.IsTrue(sink.Events.OfType<FileTransferUpdatedEvent>().Any(e => e.Status == FileTransferStatus.Timeout));
            }
            else
            {
                Assert.IsTrue(store.TryCancelIncoming(id, "peer"));
            }
            Assert.IsFalse(store.TryGet(id, out _));
            Assert.AreEqual(1, directory.GetFiles().Length);
            CollectionAssert.AreEqual(original, await File.ReadAllBytesAsync(target));
        }
        finally
        {
            store.TryCancelIncoming(id, "peer");
            directory.Delete(recursive: true);
        }
    }

    [TestMethod]
    [DataRow(4)]
    [DataRow(214)]
    public async Task ResumableFile_KeepsWrittenPrefixWhenListenerIsReboundDuringProgress(int stemLength)
    {
        const int prefixLength = 1024 * 1024;
        using var connection = new CancellationTokenSource();
        var sink = new RecordingSink { OnProgress = connection.Cancel };
        using var store = new FileTransferSessionStore(sink);
        var codec = new MessageCodecRegistry();
        var dispatcher = new DeviceMessageDispatcher(codec, sink, new FileTransferPayloadHandler(sink, store));
        using var expected = new MemoryStream(new byte[prefixLength + 1], writable: true);
        expected.Position = prefixLength;
        expected.WriteByte(42);
        var id = Guid.NewGuid();
        var directory = Directory.CreateTempSubdirectory("kitopia-attachment-rebind-");
        var target = Path.Combine(directory.FullName, new string('a', stemLength) + ".bin");
        Assert.IsTrue(store.TryAdd(new FileTransferSession
        {
            ConversationId = "peer", TransferId = id, FileName = "file.bin", SizeBytes = expected.Length,
            IsIncoming = true, State = FileTransferState.Offered
        }));
        Assert.IsTrue(store.TryAccept(id, "peer", target, null));
        Assert.IsTrue(codec.TryEncode(new FileChatMessage("peer", id, "file.bin", expected.Length), out var envelope));
        try
        {
            Assert.AreEqual(0L, store.GetAttachmentOffset(id, "peer", expected.Length, isDirectImage: false));
            var prefix = PipeReader.Create(new MemoryStream(new byte[prefixLength]));
            try
            {
                Assert.AreEqual((long)prefixLength,
                    await dispatcher.DispatchAttachmentAsync(envelope, prefix, expected.Length, connection.Token));
            }
            finally { await prefix.CompleteAsync(); }
            Assert.IsTrue(connection.IsCancellationRequested);
            Assert.IsFalse(File.Exists(target));
            Assert.AreEqual((long)prefixLength, store.GetAttachmentOffset(id, "peer", expected.Length, false));

            var tail = PipeReader.Create(new MemoryStream([42]));
            try
            {
                Assert.AreEqual(-3L, await dispatcher.DispatchAttachmentAsync(new DataEnvelope
                {
                    Route = envelope.Route, Command = envelope.Command, ChannelId = envelope.ChannelId,
                    StreamType = envelope.StreamType, ContentType = envelope.ContentType, Metadata = envelope.Metadata,
                    Sequence = prefixLength
                }, tail, 1, CancellationToken.None));
            }
            finally { await tail.CompleteAsync(); }
            CollectionAssert.AreEqual(expected.ToArray(), await File.ReadAllBytesAsync(target));
            Assert.HasCount(1, directory.GetFiles());
        }
        finally
        {
            store.TryRemove(id, out _);
            directory.Delete(recursive: true);
        }
    }

    private sealed class TestTimeProvider : TimeProvider
    {
        private TestTimer? _timer;
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(TimeSpan elapsed) => _ticks += elapsed.Ticks;
        public TimeSpan CurrentDueTime => _timer!.DueTime;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            _timer = new TestTimer(callback, state);

        public Action CurrentCallback => _timer!.Fire;
        public void FireCurrentTimer() => _timer!.Fire();

        private sealed class TestTimer(TimerCallback callback, object? state) : ITimer
        {
            public TimeSpan DueTime { get; private set; }
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                DueTime = dueTime;
                return true;
            }
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            public void Fire() => callback(state);
        }
    }

    private sealed class RecordingSink : IIncomingMessageSink
    {
        public List<DeviceMessageEvent> Events { get; } = [];
        public Action? OnProgress { get; init; }

        public ValueTask PublishAsync(
            Kitopia.Feature.DeviceCommunication.Messages.AppMessage message,
            CancellationToken cancellationToken = default)
        {
            Events.Add(DeviceMessageEventFactory.FromMessage(message));
            return ValueTask.CompletedTask;
        }

        public ValueTask PublishEventAsync(
            DeviceMessageEvent messageEvent,
            CancellationToken cancellationToken = default)
        {
            if (messageEvent is FileTransferUpdatedEvent { Status: FileTransferStatus.InProgress }) OnProgress?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            Events.Add(messageEvent);
            return ValueTask.CompletedTask;
        }
    }
}
