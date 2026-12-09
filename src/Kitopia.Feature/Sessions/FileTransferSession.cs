namespace Kitopia.Feature.DeviceCommunication.Sessions;

public enum FileTransferState
{
    Offered = 1,
    Accepted = 2,
    Rejected = 3,
    Cancelled = 4,
    Completed = 5,
    Receiving = 6
}

public sealed class FileTransferSession
{
    public required string ConversationId { get; init; }
    public required Guid TransferId { get; init; }
    public required string FileName { get; init; }
    public required long SizeBytes { get; init; }
    public bool IsIncoming { get; init; }
    public string? ContentType { get; init; }
    public FileTransferState State { get; set; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public string? SavePath { get; set; }
    public Func<CancellationToken, ValueTask<Stream>>? OpenWriteStreamAsync { get; set; }
    internal CancellationTokenSource? ReceiveCancellation { get; set; }
    internal Action? CancelSend { get; init; }
    internal bool IsDirectImage { get; init; }
    internal bool IsResumable { get; set; }
    internal long ReceivedBytes { get; set; }
    internal long LastAttachmentProgress { get; set; }
    internal string? StagingPath { get; set; }
    internal ITimer? AttachmentExpiry { get; set; }
}
