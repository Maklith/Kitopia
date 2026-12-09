using Kitopia.Feature.DeviceCommunication.Application;
using Kitopia.Feature.DeviceCommunication.Protocol;

namespace Kitopia.Feature.DeviceCommunication.Sessions;

public sealed class FileTransferSessionStore(IIncomingMessageSink? incomingMessageSink = null, TimeProvider? timeProvider = null)
    : IFileTransferSessionStore, IDisposable
{
    private const int MaximumPendingIncomingOffers = 128;
    private const int MaximumResumableSessions = 128;
    private static readonly TimeSpan IncomingOfferLifetime = TimeSpan.FromMinutes(10);
    private readonly object _sync = new();
    private readonly Dictionary<Guid, FileTransferSession> _sessions = new();
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private int _resumableSessions;
    private bool _disposed;

    public bool TryAdd(FileTransferSession session)
    {
        lock (_sync)
        {
            if (_disposed || _sessions.ContainsKey(session.TransferId))
            {
                return false;
            }

            if (session.IsIncoming && session.State == FileTransferState.Offered)
            {
                var now = DateTimeOffset.UtcNow;
                List<Guid>? expired = null;
                var pendingCount = 0;
                foreach (var pair in _sessions)
                {
                    var existing = pair.Value;
                    if (!existing.IsIncoming || existing.State != FileTransferState.Offered)
                    {
                        continue;
                    }

                    if (now - existing.CreatedAt >= IncomingOfferLifetime)
                    {
                        (expired ??= []).Add(pair.Key);
                        continue;
                    }

                    pendingCount++;
                }

                if (expired is not null)
                {
                    foreach (var id in expired)
                    {
                        _sessions.Remove(id);
                    }
                }

                if (pendingCount >= MaximumPendingIncomingOffers)
                {
                    return false;
                }
            }

            return _sessions.TryAdd(session.TransferId, session);
        }
    }

    public bool TryGet(Guid transferId, out FileTransferSession session)
    {
        lock (_sync)
        {
            return _sessions.TryGetValue(transferId, out session!);
        }
    }

    public bool TryAccept(Guid transferId, string conversationId, string savePath,
        Func<CancellationToken, ValueTask<Stream>>? openWriteStreamAsync)
    {
        lock (_sync)
        {
            if (!_sessions.TryGetValue(transferId, out var session) ||
                session.State != FileTransferState.Offered ||
                !session.IsIncoming ||
                !string.Equals(session.ConversationId, conversationId, StringComparison.Ordinal) ||
                session.SizeBytes < 0)
            {
                return false;
            }

            if (DateTimeOffset.UtcNow - session.CreatedAt >= IncomingOfferLifetime)
            {
                _sessions.Remove(transferId);
                return false;
            }

            session.SavePath = savePath;
            session.OpenWriteStreamAsync = openWriteStreamAsync;
            session.State = FileTransferState.Accepted;
            return true;
        }
    }

    public bool TryBeginReceive(Guid transferId, string conversationId, long? sizeBytes,
        out FileTransferSession session, out CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            if (!_sessions.TryGetValue(transferId, out session!) ||
                !session.IsIncoming ||
                session.State != FileTransferState.Accepted ||
                !string.Equals(session.ConversationId, conversationId, StringComparison.Ordinal) ||
                session.SizeBytes != sizeBytes || session.IsResumable ||
                (string.IsNullOrWhiteSpace(session.SavePath) && session.OpenWriteStreamAsync is null))
            {
                session = null!;
                cancellationToken = default;
                return false;
            }

            session.ReceiveCancellation = new CancellationTokenSource();
            session.State = FileTransferState.Receiving;
            cancellationToken = session.ReceiveCancellation.Token;
            return true;
        }
    }

    public long GetAttachmentOffset(Guid transferId, string conversationId, long sizeBytes, bool isDirectImage)
    {
        lock (_sync)
        {
            var status = GetAttachmentOffsetLocked(transferId, conversationId, sizeBytes, isDirectImage, out var session);
            if (status >= 0 && !session!.IsResumable)
            {
                if (_resumableSessions >= MaximumResumableSessions) return AttachmentTransfer.Busy;
                RegisterAttachment(session);
                ArmAttachmentExpiry(session);
            }
            return status;
        }
    }

    public long BeginAttachmentReceive(Guid transferId, string conversationId, long sizeBytes, bool isDirectImage,
        long offset, out FileTransferSession? session, out CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            cancellationToken = default;
            var status = GetAttachmentOffsetLocked(transferId, conversationId, sizeBytes, isDirectImage, out session);
            if (status < 0 || status != offset || !session!.IsResumable)
            {
                session = null;
                return status >= 0 ? AttachmentTransfer.Invalid : status;
            }

            if (_timeProvider.GetElapsedTime(session.LastAttachmentProgress) >= AttachmentTransfer.IdleLifetime)
            {
                session = null;
                return AttachmentTransfer.Missing;
            }

            session.AttachmentExpiry?.Dispose();
            session.AttachmentExpiry = null;
            session.ReceiveCancellation = new CancellationTokenSource();
            session.State = FileTransferState.Receiving;
            cancellationToken = session.ReceiveCancellation.Token;
            return status;
        }
    }

    public long BeginDirectImage(FileTransferSession session)
    {
        lock (_sync)
        {
            var status = GetAttachmentOffsetLocked(session.TransferId, session.ConversationId, session.SizeBytes,
                isDirectImage: true, out _);
            if (status != AttachmentTransfer.Missing) return status;
            if (_disposed || _sessions.ContainsKey(session.TransferId)) return AttachmentTransfer.Invalid;
            if (_resumableSessions >= MaximumResumableSessions) return AttachmentTransfer.Busy;
            _sessions.Add(session.TransferId, session);
            RegisterAttachment(session);
            ArmAttachmentExpiry(session);
            return 0;
        }
    }

    private long GetAttachmentOffsetLocked(Guid transferId, string conversationId, long sizeBytes, bool isDirectImage,
        out FileTransferSession? session)
    {
        if (!_sessions.TryGetValue(transferId, out session) || !session.IsIncoming ||
            !string.Equals(session.ConversationId, conversationId, StringComparison.Ordinal))
        {
            return AttachmentTransfer.Missing;
        }
        if (session.SizeBytes != sizeBytes || session.IsDirectImage != isDirectImage) return AttachmentTransfer.Invalid;
        return session.State switch
        {
            FileTransferState.Accepted when session.IsDirectImage || !string.IsNullOrWhiteSpace(session.SavePath) ||
                                            session.OpenWriteStreamAsync is not null => session.ReceivedBytes,
            FileTransferState.Receiving => AttachmentTransfer.Busy,
            FileTransferState.Completed when session.IsResumable => AttachmentTransfer.Completed,
            _ => AttachmentTransfer.Missing
        };
    }

    public bool EndAttachmentReceive(FileTransferSession session, long receivedBytes, bool completed)
    {
        lock (_sync)
        {
            var cancelled = session.ReceiveCancellation!.IsCancellationRequested;
            session.ReceiveCancellation.Dispose();
            session.ReceiveCancellation = null;
            if (completed || receivedBytes > session.ReceivedBytes)
                session.LastAttachmentProgress = _timeProvider.GetTimestamp();
            session.ReceivedBytes = receivedBytes;
            session.State = completed ? FileTransferState.Completed : FileTransferState.Accepted;
            if (_disposed || cancelled && !completed)
            {
                DeleteStagingFile(session);
                if (_sessions.GetValueOrDefault(session.TransferId) == session)
                    TryRemove(session.TransferId, out _);
                return completed;
            }
            if (completed) DeleteStagingFile(session);
            ArmAttachmentExpiry(session);
            return true;
        }
    }

    public void FailAttachmentReceive(FileTransferSession session)
    {
        lock (_sync)
        {
            session.ReceiveCancellation?.Dispose();
            session.ReceiveCancellation = null;
            DeleteStagingFile(session);
            if (_sessions.GetValueOrDefault(session.TransferId) == session)
                TryRemove(session.TransferId, out _);
        }
    }

    private void RegisterAttachment(FileTransferSession session)
    {
        session.IsResumable = true;
        session.LastAttachmentProgress = _timeProvider.GetTimestamp();
        _resumableSessions++;
    }

    private void ArmAttachmentExpiry(FileTransferSession session)
    {
        // Identify each lease so a callback already queued when receive started cannot expire a newer lease.
        ITimer? lease = null;
        lease = _timeProvider.CreateTimer(_ => ExpireAttachment(session, lease!), null,
            Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        session.AttachmentExpiry = lease;
        var remaining = AttachmentTransfer.IdleLifetime - _timeProvider.GetElapsedTime(session.LastAttachmentProgress);
        lease.Change(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
    }

    private void ExpireAttachment(FileTransferSession session, ITimer lease)
    {
        bool incompleteFile;
        lock (_sync)
        {
            if (session.AttachmentExpiry != lease) return;
            incompleteFile = session.State != FileTransferState.Completed && !session.IsDirectImage;
            TryRemove(session.TransferId, out _);
        }
        if (incompleteFile && incomingMessageSink is not null)
        {
            _ = incomingMessageSink.PublishEventAsync(new FileTransferUpdatedEvent(session.ConversationId,
                session.TransferId, FileTransferDirection.Download, FileTransferStatus.Timeout, session.FileName,
                session.ReceivedBytes, session.SizeBytes, "resume_expired", _timeProvider.GetUtcNow())).AsTask();
        }
    }

    private static void DeleteStagingFile(FileTransferSession session)
    {
        if (session.StagingPath is not { } path) return;
        session.StagingPath = null;
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public bool TryRemoveIncomingOffer(Guid transferId, string conversationId)
    {
        lock (_sync)
        {
            return _sessions.TryGetValue(transferId, out var session) &&
                   session.IsIncoming &&
                   session.State == FileTransferState.Offered &&
                   string.Equals(session.ConversationId, conversationId, StringComparison.Ordinal) &&
                   _sessions.Remove(transferId);
        }
    }

    public bool TryCancelIncoming(Guid transferId, string conversationId)
    {
        lock (_sync)
        {
            if (!_sessions.TryGetValue(transferId, out var session) ||
                !session.IsIncoming ||
                !string.Equals(session.ConversationId, conversationId, StringComparison.Ordinal))
            {
                return false;
            }

            if (session.State == FileTransferState.Receiving)
            {
                session.ReceiveCancellation?.Cancel();
                return true;
            }

            return session.State is FileTransferState.Offered or FileTransferState.Accepted &&
                   TryRemove(transferId, out _);
        }
    }

    public bool TryUpdateState(Guid transferId, FileTransferState expected, FileTransferState next)
    {
        lock (_sync)
        {
            if (!_sessions.TryGetValue(transferId, out var session) || session.State != expected)
            {
                return false;
            }

            session.State = next;
            return true;
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var session in _sessions.Values.ToArray())
            {
                if (session.State == FileTransferState.Receiving) session.ReceiveCancellation?.Cancel();
                else TryRemove(session.TransferId, out _);
            }
        }
    }

    public bool TryRemove(Guid transferId, out FileTransferSession session)
    {
        lock (_sync)
        {
            if (!_sessions.Remove(transferId, out session!)) return false;
            if (session.IsResumable)
            {
                _resumableSessions--;
                session.AttachmentExpiry?.Dispose();
                session.AttachmentExpiry = null;
                if (session.State == FileTransferState.Receiving) session.ReceiveCancellation?.Cancel();
                else DeleteStagingFile(session);
            }
            return true;
        }
    }
}
