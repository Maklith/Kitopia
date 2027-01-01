using System.Runtime.InteropServices;
using Avalonia.Input.Platform;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Kitopia.Feature.DeviceCommunication.Application;

namespace Kitopia.Mobile.Services;

public sealed class MobileChatClipboardService : IChatClipboardService
{
    private readonly MobileTopLevelContext _topLevel;

    public MobileChatClipboardService(MobileTopLevelContext topLevel)
    {
        _topLevel = topLevel;
    }

    public async ValueTask<ChatClipboardContent> ReadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var clipboard = _topLevel.CurrentTopLevel?.Clipboard;
        if (clipboard is null)
        {
            return new ChatClipboardContent(null, null, []);
        }

        string? text = null;
        try
        {
            text = await clipboard.TryGetTextAsync();
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
        }

        cancellationToken.ThrowIfCancellationRequested();

        IReadOnlyList<string> files = [];
        try
        {
            var storageItems = await clipboard.TryGetFilesAsync();
            files = await ResolveClipboardFilesAsync(storageItems, cancellationToken);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
        }

        byte[]? imagePng = null;
        try
        {
            using var bitmap = await clipboard.TryGetBitmapAsync();
            if (bitmap is not null)
            {
                await using var imageStream = new MemoryStream();
                bitmap.Save(imageStream, PngBitmapEncoderOptions.Default);
                imagePng = imageStream.ToArray();
            }
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
        }

        cancellationToken.ThrowIfCancellationRequested();
        return new ChatClipboardContent(text, imagePng, files);
    }

    public async ValueTask<bool> SetTextAsync(
        string text,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var clipboard = _topLevel.CurrentTopLevel?.Clipboard;
        if (clipboard is null)
        {
            return false;
        }

        try
        {
            await clipboard.SetTextAsync(text);
            cancellationToken.ThrowIfCancellationRequested();
            return true;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    public async ValueTask<bool> SetImageAsync(
        ReadOnlyMemory<byte> imagePng,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var clipboard = _topLevel.CurrentTopLevel?.Clipboard;
        if (clipboard is null || imagePng.IsEmpty)
        {
            return false;
        }

        try
        {
            using var imageStream = MemoryMarshal.TryGetArray(imagePng, out var bytes)
                ? new MemoryStream(bytes.Array!, bytes.Offset, bytes.Count, writable: false)
                : new MemoryStream(imagePng.ToArray(), writable: false);
            using var bitmap = new Bitmap(imageStream);
            await clipboard.SetBitmapAsync(bitmap);
            cancellationToken.ThrowIfCancellationRequested();
            return true;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    private static async Task<IReadOnlyList<string>> ResolveClipboardFilesAsync(
        IReadOnlyList<IStorageItem>? storageItems,
        CancellationToken cancellationToken)
    {
        if (storageItems is null || storageItems.Count == 0)
        {
            return [];
        }

        var files = new List<string>(storageItems.Count);
        foreach (var item in storageItems)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (item is not IStorageFile storageFile)
            {
                continue;
            }

            if (storageFile.Path.IsFile && File.Exists(storageFile.Path.LocalPath))
            {
                files.Add(storageFile.Path.LocalPath);
                continue;
            }

            try
            {
                files.Add(await MobileFileCache.CopyAsync(
                    storageFile.Name, storageFile.OpenReadAsync, cancellationToken: cancellationToken));
            }
            catch
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
        }

        return files;
    }
}
