namespace Kitopia.Feature.DeviceCommunication.Application;

public sealed record ChatFileSaveTarget(
    string DisplayPath,
    string? LocalPath,
    Func<CancellationToken, ValueTask<Stream>> OpenWriteAsync)
{
    public ValueTask AcceptAsync(IMessageAppService service, string deviceId, Guid transferId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(service);
        return LocalPath is { } path
            ? service.AcceptFileAsync(deviceId, transferId, path, cancellationToken)
            : service.AcceptFileAsync(deviceId, transferId, DisplayPath, OpenWriteAsync, cancellationToken);
    }

    public Task CopyFromAsync(Stream source, CancellationToken cancellationToken = default) =>
        WriteAsync(LocalPath, OpenWriteAsync, async destination =>
        {
            var remaining = source.CanSeek ? source.Length - source.Position : (long?)null;
            await source.CopyToAsync(destination, cancellationToken);
            if (LocalPath is not null && remaining is { } expected && destination.Length != expected)
                throw new EndOfStreamException("The source file length changed while copying.");
        }, cancellationToken);

    internal static async Task WriteAsync(string? localPath, Func<CancellationToken, ValueTask<Stream>>? openWrite,
        Func<Stream, Task> write, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (localPath is null) ArgumentNullException.ThrowIfNull(openWrite);
        var temporaryPath = localPath is null ? null : CreateStagingPath(localPath);
        var stream = temporaryPath is null
            ? await openWrite!(token)
            : new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                64 * 1024, useAsync: true);
        try
        {
            await using (stream)
            {
                if (temporaryPath is null && stream.CanSeek)
                {
                    stream.SetLength(0);
                    stream.Position = 0;
                }
                await write(stream);
                await stream.FlushAsync(token);
            }
            token.ThrowIfCancellationRequested();
            if (temporaryPath is null) return;
            CommitLocalFile(temporaryPath, localPath!);
            temporaryPath = null;
        }
        finally
        {
            if (temporaryPath is not null)
            {
                try { File.Delete(temporaryPath); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    internal static string CreateStagingPath(string? localPath)
    {
        var directory = localPath is null ? Path.GetTempPath() : Path.GetDirectoryName(Path.GetFullPath(localPath))!;
        Directory.CreateDirectory(directory);
        // The destination name may already occupy the entire filesystem component limit.
        return Path.Combine(directory, $".kitopia-attachment.{Guid.NewGuid():N}.tmp");
    }

    internal static void CommitLocalFile(string stagingPath, string savePath)
    {
        if (File.Exists(savePath)) File.Replace(stagingPath, savePath, null);
        else File.Move(stagingPath, savePath);
    }

    public static ChatFileSaveTarget FromLocalPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        return new ChatFileSaveTarget(
            path,
            path,
            _ => new ValueTask<Stream>(new FileStream(
                path,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                64 * 1024,
                useAsync: true)));
    }
}

public interface IChatAttachmentStore
{
    Task<IReadOnlyList<string>> PickFilesToSendAsync(CancellationToken cancellationToken = default);

    Task<ChatFileSaveTarget?> PickSaveTargetAsync(
        string suggestedFileName,
        CancellationToken cancellationToken = default);

    byte[]? GetFileIconPng(string path) => null;
}
