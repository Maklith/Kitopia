using System.Drawing.Imaging;
using Avalonia.Threading;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.Utils;
using Kitopia.Desktop.Features.Search;
using PluginCore;
using Vanara.Extensions;
using Vanara.PInvoke;

namespace Kitopia.Desktop.Platform.Windows.AppTools;

public class AppToolService : IAppToolService
{
    public static (long StartTimeTicks, TimeSpan ProcessorTime)? ReadProcessTimes(System.Diagnostics.Process process)
    {
        using var handle = Kernel32.OpenProcess(
            (uint)Kernel32.ProcessAccess.PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)process.Id);
        if (handle.IsInvalid || !Kernel32.GetProcessTimes(handle, out var creation, out _, out var kernel, out var user))
        {
            return null;
        }

        return (DateTime.FromFileTimeUtc((long)creation.ToUInt64()).Ticks,
            TimeSpan.FromTicks((long)(kernel.ToUInt64() + user.ToUInt64())));
    }

    public void LoadIcon(SearchViewItem item)
    {
        IconTools.GetIconByItem(item);
    }

    public void LoadIcon(Kitopia.Desktop.Features.CustomScenario.CustomScenario item)
    {
        IconTools.GetIconByItem(item);
    }

    public void LoadIcon(string filePath, Action<Avalonia.Media.Imaging.Bitmap?> callback)
    {
        Task.Run(() =>
        {
            try
            {
                using var icon = IconTools.GetIconFromImageList(filePath);
                if (icon is null)
                {
                    Dispatcher.UIThread.InvokeAsync(() => callback(null));
                    return;
                }

                using var bm = icon.ToBitmap();
                var resized = new System.Drawing.Bitmap(bm, new System.Drawing.Size(64, 64));
                var avaloniaBitmap = resized.ToAvaloniaBitmap();
                Dispatcher.UIThread.InvokeAsync(() => callback(avaloniaBitmap));
            }
            catch
            {
                Dispatcher.UIThread.InvokeAsync(() => callback(null));
            }
        });
    }

    public byte[]? GetFileIconPng(string filePath)
    {
        try
        {
            using var icon = IconTools.GetIconFromImageList(filePath);
            if (icon is null) return null;
            using var bm = icon.ToBitmap();
            using var resized = new System.Drawing.Bitmap(bm, new System.Drawing.Size(64, 64));
            using var ms = new MemoryStream();
            resized.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
            return ms.ToArray();
        }
        catch
        {
            return null;
        }
    }
}
