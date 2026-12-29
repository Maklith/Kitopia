#region

using System.Collections.Concurrent;
using System.Drawing;
using System.Text.RegularExpressions;
using System.Threading.RateLimiting;
using System.Xml;
using Avalonia.Threading;
using Kitopia.Desktop.Features.Services;
using Kitopia.Desktop.Features.Utils;
using PeNet;
using PluginCore;
using Polly;
using Polly.Retry;
using Serilog;
using Vanara.PInvoke;
using Bitmap = Avalonia.Media.Imaging.Bitmap;

#endregion

namespace Kitopia.Desktop.Platform.Windows;

internal partial class IconTools
{
    private static readonly ILogger Logger = LogManager.Logger.ForContext<IconTools>();

    private static readonly ResiliencePipeline ResiliencePipeline = new ResiliencePipelineBuilder()
        .AddConcurrencyLimiter(new ConcurrencyLimiterOptions
        {
            PermitLimit = 1,
            QueueLimit = Int32.MaxValue
        })
        .AddRetry(
            new RetryStrategyOptions
            {
                ShouldHandle = new PredicateBuilder().Handle<Exception>(exception =>
                {
                    Logger.Error(exception, "错误");
                    return true;
                }),
                Delay = TimeSpan.FromSeconds(1),
                MaxRetryAttempts = 5,
                BackoffType = DelayBackoffType.Linear,
                UseJitter = true
            }).Build();

    private const int IconCacheCapacity = 500;
    private const int IconSize = 64;

    private static readonly IconCache Icons = new(IconCacheCapacity);

    private static Bitmap ResizeToAvaloniaBitmap(User32.SafeHICON handle)
    {
        using var icon = Icon.FromHandle(handle.DangerousGetHandle());
        return ResizeToAvaloniaBitmap(icon.ToBitmap());
    }

    private static Bitmap ResizeToAvaloniaBitmap(System.Drawing.Bitmap source)
    {
        // ToAvaloniaBitmap takes ownership of the bitmap it converts.
        if (source.Width == IconSize && source.Height == IconSize)
            return source.ToAvaloniaBitmap();

        using (source)
            return new System.Drawing.Bitmap(source, IconSize, IconSize).ToAvaloniaBitmap();
    }

    private sealed class IconCache
    {
        private readonly int _capacity;
        private readonly ConcurrentDictionary<string, Bitmap> _dict;
        private readonly ConcurrentQueue<string> _order;

        public IconCache(int capacity)
        {
            _capacity = capacity;
            _dict = new();
            _order = new();
        }

        public bool TryGet(string key, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Bitmap? icon)
        {
            return _dict.TryGetValue(key, out icon);
        }

        public void Add(string key, Bitmap icon)
        {
            if (!_dict.TryAdd(key, icon))
                return;

            _order.Enqueue(key);

            while (_order.Count > _capacity && _order.TryDequeue(out var oldest))
                _dict.TryRemove(oldest, out _);
        }
    }


    private static User32.SafeHICON? GetImageListIconHandle(string path, Shell32.SHIL size)
    {
        var shfi = new Shell32.SHFILEINFO();
        var result = Shell32.SHGetFileInfo(path, 0, ref shfi, Shell32.SHFILEINFO.Size, Shell32.SHGFI.SHGFI_SYSICONINDEX);
        if (result == IntPtr.Zero) return null;

        var hres = Shell32.SHGetImageList(size, typeof(ComCtl32.IImageList).GUID, out var listObj);
        if (hres.Failed || listObj is not ComCtl32.IImageList imgList) return null;
        return imgList.GetIcon(shfi.iIcon, ComCtl32.IMAGELISTDRAWFLAGS.ILD_TRANSPARENT);
    }

    public static Icon? GetIconFromImageList(string path, Shell32.SHIL size = Shell32.SHIL.SHIL_EXTRALARGE)
    {
        try
        {
            using var hIcon = GetImageListIconHandle(path, size);
            if (hIcon is null || hIcon.IsInvalid) return null;
            using var icon = Icon.FromHandle(hIcon.DangerousGetHandle());
            return (Icon)icon.Clone();
        }
        catch
        {
            return null;
        }
    }

    internal static Bitmap? LoadIconBitmap(string path, string cacheKey)
    {
        try
        {
            path = Environment.ExpandEnvironmentVariables(path);
            switch (Path.GetExtension(path))
            {
                case ".png":
                case ".bmp":
                case ".ico":
                case ".jpg":
                {
                    if (!File.Exists(path)) return null;

                    return ResizeToAvaloniaBitmap(new System.Drawing.Bitmap(path));
                }
                case ".msc":
                {
                    var document = new XmlDocument();
                    document.Load(path);
                    if (document.SelectSingleNode("MMC_ConsoleFile/VisualAttributes/Icon") is not XmlElement element)
                        return null;

                    var index = int.Parse(element.GetAttribute("Index"));
                    if (cacheKey.Contains("taskschd.msc")) index++;
                    path = Path.Combine(Environment.SystemDirectory, Path.GetFileName(element.GetAttribute("File")));
                    using var icon = Icon.ExtractIcon(path, index, 48);
                    if (icon is not null) return ResizeToAvaloniaBitmap(icon.ToBitmap());
                    break;
                }
            }

            var match = MyRegex().Match(path);
            if (match.Success)
            {
                path = match.Groups[1].Value;
                var iconIndex = int.Parse(match.Groups[2].Value);
                try
                {
                    using var icon = Icon.ExtractIcon(path, iconIndex);
                    if (icon is not null) return ResizeToAvaloniaBitmap(icon.ToBitmap());
                }
                catch (Exception e)
                {
                    Logger.Error(e, "ExtractIcon获取图标失败");
                }

                var iconByPe = GetIconByPe(path);
                if (iconByPe is not null) return iconByPe;
            }

            using var hIcon = GetImageListIconHandle(path, Shell32.SHIL.SHIL_EXTRALARGE);
            return hIcon is null || hIcon.IsInvalid ? null : ResizeToAvaloniaBitmap(hIcon);
        }
        catch (Exception e)
        {
            Logger.Error(e, $"获取图标失败，路径：{path}，缓存键：{cacheKey}");
            return null;
        }
    }

    internal static Bitmap? GetIconByPe(string path)
    {
        var first = new PeFile(path).Icons().FirstOrDefault();
        if (first is null) return null;

        using var stream = new MemoryStream(first);
        return ResizeToAvaloniaBitmap(new System.Drawing.Bitmap(stream));
    }

    internal static void GetIconByItem(SearchViewItem t)
    {
        //Log.Debug($"为{t.OnlyKey}生成Icon");
        {
            switch (t.FileType)
            {
                case FileType.自定义情景:
                {
                    LoadScenarioIcon(t.OnlyKey.Split(':')[1], icon => t.Icon = icon);
                    break;
                }
                case FileType.命令:
                case FileType.便签:
                case FileType.数学运算:
                case FileType.剪贴板图像:
                case FileType.None:
                    break;
                case FileType.应用程序:
                    GetIcon(string.IsNullOrWhiteSpace(t.IconPath) ? t.OnlyKey : t.IconPath, t);
                    break;
                case FileType.Word文档:
                case FileType.PPT文档:
                case FileType.Excel文档:
                case FileType.PDF文档:
                case FileType.图像:
                case FileType.文件:
                    GetIcon(t.OnlyKey, t);
                    break;
                case FileType.文件夹:
                    GetIconByPath(t.OnlyKey, t);
                    break;
                case FileType.URL:
                    if (t.IconPath is not null)
                    {
                        GetIcon(t.IconPath, t);
                    }

                    break;
                case FileType.自定义:
                    if (t.GetIconAction != null)
                    {
                        ResiliencePipeline.ExecuteAsync(async e =>
                        {
                            await Task.Run(() =>
                            {
                                try
                                {
                                    var icon = t.GetIconAction(t);
                                    t.Icon = icon;
                                }
                                catch (Exception exception)
                                {
                                    Logger.Error(exception, "GetIconAction执行失败");
                                }
                            }, e);
                        });
                    }

                    break;
                case FileType.UWP应用:
                    if (!string.IsNullOrWhiteSpace(t.IconPath))
                    {
                        GetIcon(t.IconPath, t);
                    }

                    break;

                default:
                    if (t.GetIconAction != null)
                    {
                        ResiliencePipeline.ExecuteAsync(async e =>
                        {
                            await Task.Run(() =>
                            {
                                try
                                {
                                    var icon = t.GetIconAction(t);
                                    t.Icon = icon;
                                }
                                catch (Exception exception)
                                {
                                    Logger.Error(exception, "GetIconAction执行失败");
                                }
                            }, e);
                        });
                        break;
                    }

                    if (t.IconPath is not null)
                    {
                        GetIcon(t.IconPath, t);
                        break;
                    }

                    GetIcon(t.OnlyKey, t);
                    break;
            }
        }

        //Log.Debug(t.OnlyKey);

        //
    }

    internal static void GetIconByItem(Kitopia.Desktop.Features.CustomScenario.CustomScenario t) =>
        LoadScenarioIcon(t.Uuid, icon => t.Icon = icon);

    private static void LoadScenarioIcon(string uuid, Action<Bitmap> apply)
    {
        var path = KitopiaPaths.GetCustomScenarioIconPath(uuid);
        if (!File.Exists(path)) return;
        var version = File.GetLastWriteTimeUtc(path);
        var key = $"{path}:{version.Ticks}";
        // A replacement can finish while the previous result is waiting on the UI thread.
        void Publish(Bitmap icon)
        {
            if (Dispatcher.UIThread.CheckAccess()) ApplyCurrent();
            else Dispatcher.UIThread.Post(ApplyCurrent);

            void ApplyCurrent()
            {
                if (File.GetLastWriteTimeUtc(path) == version) apply(icon);
            }
        }

        if (Icons.TryGet(key, out var cached)) Publish(cached);
        else ResiliencePipeline.ExecuteAsync(async token =>
        {
            await Task.Run(() =>
            {
                using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                Bitmap icon;
                try { icon = Bitmap.DecodeToWidth(stream, IconSize); }
                catch (Exception error)
                {
                    // Retrying the same invalid image would block all other queued icons.
                    Logger.Debug(error, "Invalid scenario icon {Path}", path);
                    return;
                }
                Icons.Add(key, icon);
                Publish(icon);
            }, token);
        });
    }

    private static void GetIcon(string path, SearchViewItem item)
    {
        //log.Debug(1);

        var extension = Path.GetExtension(path);
        var cacheKey = extension.Equals(".docx", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".doc", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".xls", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".xlsx", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".ppt", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".pptx", StringComparison.OrdinalIgnoreCase)
            ? extension[1..].ToLowerInvariant()
            : extension.Equals(".msc", StringComparison.OrdinalIgnoreCase)
                ? Path.GetFileName(path)
                : path;

        if (cacheKey.EndsWith("mmc.exe", StringComparison.OrdinalIgnoreCase))
        {
            cacheKey = item.Arguments?.Replace("\"", null) ?? cacheKey;
            path = cacheKey;
        }

        //缓存
        if (Icons.TryGet(cacheKey, out var icon2))
            SetIconOnUiThread(item, icon2);
        else ResiliencePipeline.ExecuteAsync(async e =>
        {
            await Task.Run(() =>
            {
                var bitmap = LoadIconBitmap(path, cacheKey);
                if (bitmap is null) return;

                Icons.Add(cacheKey, bitmap);
                item.Icon = bitmap;
            }, e);
        });
    }


    private static void GetIconByPath(string path, SearchViewItem item)
    {
        if (Icons.TryGet(path, out var fromPath))
            SetIconOnUiThread(item, fromPath);
        else ResiliencePipeline.ExecuteAsync(async e =>
        {
            await Task.Run(() =>
            {
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    var shinfo = new Shell32.SHFILEINFO();
                    var flags = Shell32.SHGFI.SHGFI_ICON | Shell32.SHGFI.SHGFI_LARGEICON;
                    // Everything may still list deleted or inaccessible directories.
                    if (attempt > 0) flags |= Shell32.SHGFI.SHGFI_USEFILEATTRIBUTES;
                    var result = Shell32.SHGetFileInfo(attempt == 0 ? path : "folder", FileAttributes.Directory,
                        ref shinfo, Shell32.SHFILEINFO.Size, flags);
                    using var hIcon = new User32.SafeHICON(shinfo.hIcon, true);
                    if (result == IntPtr.Zero || hIcon.IsInvalid) continue;

                    var bitmap = ResizeToAvaloniaBitmap(hIcon);
                    Icons.Add(path, bitmap);
                    Dispatcher.UIThread.Post(() => item.Icon = bitmap);
                    return;
                }
            }, e);
        });
    }

    private static void SetIconOnUiThread(SearchViewItem item, Bitmap icon)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            item.Icon = icon;
            return;
        }

        Dispatcher.UIThread.Post(() => item.Icon = icon);
    }

    [GeneratedRegex(@"(.+),(-?\d+)(?:#.*)?")]
    private static partial Regex MyRegex();
}
