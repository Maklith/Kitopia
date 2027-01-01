namespace Kitopia.Mobile.Services;

public static class MobileReceiveSavePathResolver
{
    public static string ResolveIncomingPath(string rootDirectory, string suggestedFileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);

        var incomingDirectory = Path.Combine(rootDirectory, "Incoming");
        Directory.CreateDirectory(incomingDirectory);

        var fileName = MobileFileCache.SanitizeFileName(suggestedFileName, "received-file");
        return Path.Combine(incomingDirectory, fileName);
    }
}
