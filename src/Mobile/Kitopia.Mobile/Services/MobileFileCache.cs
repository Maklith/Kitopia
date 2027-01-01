namespace Kitopia.Mobile.Services;

public static class MobileFileCache
{
    private static readonly HashSet<char> InvalidFileNameCharacters =
    [
        .. Path.GetInvalidFileNameChars(),
        '<', '>', ':', '"', '/', '\\', '|', '?', '*'
    ];

    public static async Task<string> CopyAsync(
        string? originalFileName,
        Func<Task<Stream>> openReadAsync,
        string? cacheRoot = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        cacheRoot ??= Path.Combine(Path.GetTempPath(), "Kitopia.Mobile", "picker-cache");
        var path = CreatePath(cacheRoot, originalFileName);
        var created = false;
        try
        {
            await using var source = await openReadAsync();
            cancellationToken.ThrowIfCancellationRequested();
            await using var target = new FileStream(
                path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true);
            created = true;
            await source.CopyToAsync(target, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            return path;
        }
        catch
        {
            try
            {
                if (created) File.Delete(path);
                Directory.Delete(Path.GetDirectoryName(path)!);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Keep the original failure and never recursively delete other files.
            }

            throw;
        }
    }

    public static string CreatePath(string cacheRoot, string? originalFileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheRoot);

        var directory = Path.Combine(cacheRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, SanitizeFileName(originalFileName));
    }

    public static string SanitizeFileName(string? fileName, string fallback = "file")
    {
        var name = fileName?.Trim() ?? string.Empty;
        var separatorIndex = name.LastIndexOfAny(['/', '\\']);
        if (separatorIndex >= 0)
        {
            name = name[(separatorIndex + 1)..];
        }

        var sanitized = new string(name
            .Select(character => InvalidFileNameCharacters.Contains(character) || char.IsControl(character)
                ? '_'
                : character)
            .ToArray())
            .Trim()
            .TrimEnd('.');

        return string.IsNullOrWhiteSpace(sanitized) ? fallback : sanitized;
    }
}
