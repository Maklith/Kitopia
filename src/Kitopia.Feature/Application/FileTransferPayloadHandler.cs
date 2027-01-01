using System.IO.Pipelines;
using Kitopia.Feature.DeviceCommunication.Messages;
using Kitopia.Feature.DeviceCommunication.Messages.Chat;
using Kitopia.Feature.DeviceCommunication.Protocol;
using Kitopia.Feature.DeviceCommunication.Sessions;

namespace Kitopia.Feature.DeviceCommunication.Application;

public sealed class FileTransferPayloadHandler
{
    private readonly IIncomingMessageSink _incomingMessageSink;
    private readonly IFileTransferSessionStore _fileTransferSessionStore;

    public FileTransferPayloadHandler(
        IIncomingMessageSink incomingMessageSink,
        IFileTransferSessionStore fileTransferSessionStore)
    {
        _incomingMessageSink = incomingMessageSink;
        _fileTransferSessionStore = fileTransferSessionStore;
    }

    public async ValueTask HandleAsync(FileChatMessage message, PipeReader payload, CancellationToken cancellationToken)
    {
        if (!_fileTransferSessionStore.TryBeginReceive(message.ChannelId, message.ConversationId,
                message.Length, out var session, out var receiveCancellationToken))
        {
            await _incomingMessageSink.PublishEventAsync(
                new FileTransferUpdatedEvent(
                    message.ConversationId,
                    message.ChannelId,
                    FileTransferDirection.Download,
                    FileTransferStatus.Failed,
                    message.FileName,
                    null,
                    message.Length,
                    "invalid_accept_session",
                    DateTimeOffset.UtcNow),
                cancellationToken);
            throw new InvalidDataException("File payload has no matching accepted offer.");
        }

        using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, receiveCancellationToken);
        var receiveToken = linkedCancellation.Token;
        var totalBytes = session.SizeBytes;

        long receivedBytes = 0;
        long lastReportedBytes = 0;
        const int progressStepBytes = 1024 * 1024;

        async ValueTask ReportProgressAsync(int written)
        {
            if (written <= 0)
            {
                return;
            }

            receivedBytes += written;
            if (receivedBytes - lastReportedBytes < progressStepBytes)
            {
                return;
            }

            var progressTotal = totalBytes > 0 ? totalBytes : Math.Max(receivedBytes, 1L);
            await _incomingMessageSink.PublishEventAsync(
                new FileTransferUpdatedEvent(
                    message.ConversationId,
                    message.ChannelId,
                    FileTransferDirection.Download,
                    FileTransferStatus.InProgress,
                    message.FileName,
                    receivedBytes,
                    progressTotal,
                    null,
                    DateTimeOffset.UtcNow),
                receiveToken);
            lastReportedBytes = receivedBytes;
        }

        try
        {
            var localPath = session.OpenWriteStreamAsync is null ? session.SavePath : null;
            await ChatFileSaveTarget.WriteAsync(localPath, session.OpenWriteStreamAsync, async fileStream =>
            {
                await using var progressStream = new ProgressReportingWriteStream(fileStream, totalBytes, ReportProgressAsync);
                await payload.CopyToAsync(progressStream, receiveToken);
                if (receivedBytes != totalBytes)
                {
                    throw new InvalidDataException("File payload length differs from its accepted offer.");
                }

                if (receivedBytes > 0 && receivedBytes != lastReportedBytes)
                {
                    var finalProgressTotal = totalBytes > 0 ? totalBytes : receivedBytes;
                    await _incomingMessageSink.PublishEventAsync(
                        new FileTransferUpdatedEvent(
                            message.ConversationId,
                            message.ChannelId,
                            FileTransferDirection.Download,
                            FileTransferStatus.InProgress,
                            message.FileName,
                            receivedBytes,
                            finalProgressTotal,
                            null,
                            DateTimeOffset.UtcNow),
                        receiveToken);
                }
            }, receiveToken);

            _fileTransferSessionStore.TryUpdateState(message.ChannelId, FileTransferState.Receiving, FileTransferState.Completed);
            _fileTransferSessionStore.TryRemove(message.ChannelId, out _);

            await _incomingMessageSink.PublishEventAsync(
                new FileTransferUpdatedEvent(
                    message.ConversationId,
                    message.ChannelId,
                    FileTransferDirection.Download,
                    FileTransferStatus.Completed,
                    message.FileName,
                    receivedBytes,
                    Math.Max(receivedBytes, totalBytes),
                    null,
                    DateTimeOffset.UtcNow)
                {
                    LocalFilePath = Path.IsPathRooted(session.SavePath) ? session.SavePath : null
                },
                CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            _fileTransferSessionStore.TryRemove(message.ChannelId, out _);
            await _incomingMessageSink.PublishEventAsync(
                new FileTransferUpdatedEvent(
                    message.ConversationId,
                    message.ChannelId,
                    FileTransferDirection.Download,
                    FileTransferStatus.Cancelled,
                    message.FileName,
                    receivedBytes,
                    Math.Max(receivedBytes, totalBytes),
                    "cancelled",
                    DateTimeOffset.UtcNow),
                CancellationToken.None);
            throw;
        }
        catch
        {
            _fileTransferSessionStore.TryRemove(message.ChannelId, out _);
            await _incomingMessageSink.PublishEventAsync(
                new FileTransferUpdatedEvent(
                    message.ConversationId,
                    message.ChannelId,
                    FileTransferDirection.Download,
                    FileTransferStatus.Failed,
                    message.FileName,
                    receivedBytes,
                    Math.Max(receivedBytes, totalBytes),
                    "receive_failed",
                    DateTimeOffset.UtcNow),
                CancellationToken.None);
            throw;
        }
        finally
        {
            session.ReceiveCancellation?.Dispose();
        }
    }

    internal async ValueTask<long> ReceiveAttachmentAsync(AppMessage message, Guid transferId, long sizeBytes,
        long sequence, PipeReader payload, long payloadLength, CancellationToken cancellationToken)
    {
        var image = message as ImageChatMessage;
        if (sequence < 0)
        {
            if (payloadLength != 0) return AttachmentTransfer.Invalid;
            if (sequence == AttachmentTransfer.BeginImage && image is not null)
            {
                return _fileTransferSessionStore.BeginDirectImage(new FileTransferSession
                {
                    ConversationId = message.ConversationId,
                    TransferId = transferId,
                    FileName = string.Empty,
                    ContentType = image.ContentType,
                    SizeBytes = sizeBytes,
                    IsIncoming = true,
                    IsDirectImage = true,
                    State = FileTransferState.Accepted
                });
            }
            return _fileTransferSessionStore.GetAttachmentOffset(transferId, message.ConversationId, sizeBytes,
                image is not null);
        }

        if (sequence > sizeBytes || payloadLength != sizeBytes - sequence) return AttachmentTransfer.Invalid;
        var status = _fileTransferSessionStore.BeginAttachmentReceive(transferId, message.ConversationId, sizeBytes,
            image is not null, sequence, out var session, out var receiveCancellation);
        if (session is null) return status;

        using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, receiveCancellation);
        // A listener rebind cancels network reads, not bytes already read or local commit.
        var connectionToken = linkedCancellation.Token;
        var received = sequence;
        var reported = sequence;
        var interrupted = false;
        byte[]? imageBytes = null;
        try
        {
            if (image is null && session.OpenWriteStreamAsync is null)
                ArgumentException.ThrowIfNullOrWhiteSpace(session.SavePath);
            var localPath = image is null && session.OpenWriteStreamAsync is null ? session.SavePath : null;
            var stagingPath = session.StagingPath ?? ChatFileSaveTarget.CreateStagingPath(localPath);
            var mode = session.StagingPath is null ? FileMode.CreateNew : FileMode.Open;
            await using (var staging = new FileStream(stagingPath, mode, FileAccess.ReadWrite,
                             FileShare.None, 64 * 1024, FileOptions.Asynchronous))
            {
                session.StagingPath = stagingPath;
                if (staging.Length != sequence) throw new InvalidDataException("Attachment staging length changed.");
                staging.Position = sequence;
                while (received < sizeBytes)
                {
                    ReadResult read;
                    try
                    {
                        read = await payload.ReadAsync(connectionToken);
                    }
                    catch (Exception ex) when (!receiveCancellation.IsCancellationRequested &&
                                               (ex is IOException or TimeoutException ||
                                                ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
                    {
                        interrupted = true;
                        break;
                    }
                    var buffer = read.Buffer;
                    receiveCancellation.ThrowIfCancellationRequested();
                    if (buffer.Length > sizeBytes - received)
                        throw new InvalidDataException("Attachment payload exceeds its declared length.");
                    foreach (var segment in buffer)
                    {
                        await staging.WriteAsync(segment, receiveCancellation);
                        received += segment.Length;
                    }
                    payload.AdvanceTo(buffer.End);
                    if (image is null && (received - reported >= 1024 * 1024 || received == sizeBytes))
                    {
                        await PublishDownloadAsync(session, received, FileTransferStatus.InProgress, null, receiveCancellation);
                        reported = received;
                    }
                    if ((read.IsCompleted || read.IsCanceled || cancellationToken.IsCancellationRequested) && received != sizeBytes)
                    {
                        interrupted = true;
                        break;
                    }
                }

                await staging.FlushAsync(receiveCancellation);
                if (!interrupted && (image is not null || session.OpenWriteStreamAsync is not null))
                {
                    staging.Position = 0;
                    if (image is not null)
                    {
                        imageBytes = new byte[(int)sizeBytes];
                        await staging.ReadExactlyAsync(imageBytes, receiveCancellation);
                    }
                    else
                    {
                        await using var target = await session.OpenWriteStreamAsync!(receiveCancellation);
                        if (target.CanSeek) target.SetLength(0);
                        await staging.CopyToAsync(target, receiveCancellation);
                        await target.FlushAsync(receiveCancellation);
                    }
                }
            }

            receiveCancellation.ThrowIfCancellationRequested();
            if (!interrupted && localPath is not null)
            {
                ChatFileSaveTarget.CommitLocalFile(stagingPath, localPath);
            }
        }
        catch
        {
            _fileTransferSessionStore.FailAttachmentReceive(session);
            if (image is null)
            {
                var cancelled = receiveCancellation.IsCancellationRequested;
                await PublishDownloadAsync(session, received, cancelled ? FileTransferStatus.Cancelled : FileTransferStatus.Failed,
                    cancelled ? "cancelled" : "receive_failed", CancellationToken.None);
            }
            throw;
        }

        if (!_fileTransferSessionStore.EndAttachmentReceive(session, received, completed: !interrupted))
        {
            if (image is null)
                await PublishDownloadAsync(session, received, FileTransferStatus.Cancelled, "cancelled", CancellationToken.None);
            return AttachmentTransfer.Missing;
        }
        if (interrupted) return received;
        if (image is not null)
        {
            await _incomingMessageSink.PublishEventAsync(DeviceMessageEventFactory.FromMessage(image, imageBytes),
                CancellationToken.None);
        }
        else
        {
            await PublishDownloadAsync(session, received, FileTransferStatus.Completed, null, CancellationToken.None);
        }
        return AttachmentTransfer.Completed;
    }

    private ValueTask PublishDownloadAsync(FileTransferSession session, long received, FileTransferStatus status,
        string? reason, CancellationToken token) => _incomingMessageSink.PublishEventAsync(
        new FileTransferUpdatedEvent(session.ConversationId, session.TransferId, FileTransferDirection.Download,
            status, session.FileName, received, session.SizeBytes, reason, DateTimeOffset.UtcNow)
        {
            LocalFilePath = status == FileTransferStatus.Completed && Path.IsPathRooted(session.SavePath)
                ? session.SavePath : null
        }, token);

    private sealed class ProgressReportingWriteStream : Stream
    {
        private readonly Stream _inner;
        private readonly long _maximumBytes;
        private readonly Func<int, ValueTask> _onWrite;
        private long _writtenBytes;

        public ProgressReportingWriteStream(Stream inner, long maximumBytes, Func<int, ValueTask> onWrite)
        {
            _inner = inner;
            _maximumBytes = maximumBytes;
            _onWrite = onWrite;
        }

        public override bool CanRead => false;
        public override bool CanSeek => _inner.CanSeek;
        public override bool CanWrite => _inner.CanWrite;
        public override long Length => _inner.Length;
        public override long Position { get => _inner.Position; set => _inner.Position = value; }
        public override void Flush() => _inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count)
        {
            if (count > _maximumBytes - _writtenBytes)
            {
                throw new InvalidDataException("File payload exceeds its accepted offer size.");
            }

            _inner.Write(buffer, offset, count);
            _writtenBytes += count;
            if (count > 0)
            {
                _onWrite(count).AsTask().GetAwaiter().GetResult();
            }
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.Length > _maximumBytes - _writtenBytes)
            {
                throw new InvalidDataException("File payload exceeds its accepted offer size.");
            }

            await _inner.WriteAsync(buffer, cancellationToken);
            _writtenBytes += buffer.Length;
            if (!buffer.IsEmpty)
            {
                await _onWrite(buffer.Length);
            }
        }

        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
        public override void SetLength(long value) => _inner.SetLength(value);
    }
}
