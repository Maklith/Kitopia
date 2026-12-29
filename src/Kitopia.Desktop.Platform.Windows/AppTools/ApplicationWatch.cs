using System.Threading.Channels;
using Kitopia.Desktop.Features.Services;
using Serilog;
using Windows.ApplicationModel;

namespace Kitopia.Desktop.Platform.Windows.AppTools;

internal sealed class ApplicationWatch(StartMenu[] menus, bool includeSystemApps) : IDisposable
{
    private static readonly ILogger Logger = LogManager.Logger.ForContext<ApplicationWatch>();
    private static readonly TimeSpan CalibrationInterval = TimeSpan.FromMinutes(20);
    private readonly List<(StartMenu Menu, FileSystemWatcher Watcher)> _watchers = [];
    private readonly Channel<Change> _events = Channel.CreateBounded<Change>(new BoundedChannelOptions(512)
    {
        SingleReader = true, FullMode = BoundedChannelFullMode.Wait
    });
    private int _overflow;
    private long _lastEvent;
    private PackageCatalog? _catalog;
    private Timer? _calibration;

    private readonly record struct Change(StartMenu? Menu = null, string? Path = null, bool Packages = false);

    internal sealed class Batch
    {
        internal bool Packages { get; set; }
        // A null list invalidates the entire root, not the other application sources.
        internal Dictionary<StartMenu, List<string>?> Paths { get; } = [];
    }

    internal void Start()
    {
        foreach (var menu in menus) Subscribe(menu);
        if (includeSystemApps)
        {
            try
            {
                _catalog = PackageCatalog.OpenForCurrentUser();
                _catalog.PackageInstalling += Installing;
                _catalog.PackageUninstalling += Uninstalling;
                _catalog.PackageUpdating += Updating;
            }
            catch (Exception exception)
            {
                Logger.Warning(exception, "无法订阅应用包事件，将使用定期校准");
            }
        }
        _calibration = new Timer(_ => Post(default), null, CalibrationInterval, CalibrationInterval);
    }

    private void Installing(PackageCatalog sender, PackageInstallingEventArgs args)
    {
        if (args.IsComplete) Post(new Change(Packages: true));
    }

    private void Uninstalling(PackageCatalog sender, PackageUninstallingEventArgs args)
    {
        if (args.IsComplete) Post(new Change(Packages: true));
    }

    private void Updating(PackageCatalog sender, PackageUpdatingEventArgs args)
    {
        if (args.IsComplete) Post(new Change(Packages: true));
    }

    private void Subscribe(StartMenu menu)
    {
        // A directory handle can follow a renamed root. Its parent also notices replacements
        // and lets us attach when the Programs directory did not exist at startup.
        if (Path.GetDirectoryName(menu.Root) is { } parent && Directory.Exists(parent))
            Watch(parent, true);
        if (Directory.Exists(menu.Root)) Watch(menu.Root, false);

        void Watch(string path, bool parentOnly)
        {
            FileSystemWatcher? watcher = null;
            try
            {
                watcher = new FileSystemWatcher(path, parentOnly ? Path.GetFileName(menu.Root) : "*")
                {
                    IncludeSubdirectories = !parentOnly,
                    NotifyFilter = parentOnly ? NotifyFilters.DirectoryName :
                        NotifyFilters.DirectoryName | NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size
                };
                watcher.Created += Changed;
                watcher.Deleted += Changed;
                watcher.Renamed += Changed;
                if (!parentOnly) watcher.Changed += Changed;
                watcher.Error += (_, _) => Post(new Change(menu));
                watcher.EnableRaisingEvents = true;
                _watchers.Add((menu, watcher));
            }
            catch (Exception exception)
            {
                watcher?.Dispose();
                Logger.Warning(exception, "无法监听开始菜单 {Path}，将在校准时重试", path);
            }

            void Changed(object sender, FileSystemEventArgs args)
            {
                if (parentOnly || string.IsNullOrEmpty(args.Name))
                {
                    Post(new Change(menu));
                    return;
                }
                if (args.ChangeType == WatcherChangeTypes.Changed && !StartMenu.IsShortcut(args.FullPath)) return;
                if (args is RenamedEventArgs renamed) Post(new Change(menu, renamed.OldFullPath));
                Post(new Change(menu, args.FullPath));
            }
        }
    }

    private void Post(Change change)
    {
        Volatile.Write(ref _lastEvent, Environment.TickCount64);
        if (_events.Writer.TryWrite(change)) return;
        Interlocked.Exchange(ref _overflow, 1);
        _events.Writer.TryWrite(default);
    }

    internal async Task<Batch?> NextAsync(CancellationToken cancellationToken)
    {
        var reader = _events.Reader;
        await reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false);
        // Wait for one quiet second, but cap the wait during a long install. No idle polling.
        var deadline = Environment.TickCount64 + 5000;
        while (true)
        {
            var delay = Math.Min(deadline, Volatile.Read(ref _lastEvent) + 1000) - Environment.TickCount64;
            if (delay <= 0) break;
            await Task.Delay((int)delay, cancellationToken).ConfigureAwait(false);
        }

        var batch = new Batch();
        var full = false;
        var count = reader.Count;
        while (count-- > 0 && reader.TryRead(out var change))
        {
            if (change.Packages) batch.Packages = true;
            else if (change.Menu is not { } menu) full = true;
            else if (change.Path is null) batch.Paths[menu] = null;
            else
            {
                if (!batch.Paths.TryGetValue(menu, out var paths)) batch.Paths[menu] = paths = [];
                paths?.Add(change.Path);
            }
        }

        // Reattach before scanning so events during reconciliation are queued for the next batch.
        if (Interlocked.Exchange(ref _overflow, 0) != 0) full = true;
        foreach (var menu in menus)
        {
            if (!full && (!batch.Paths.TryGetValue(menu, out var paths) || paths is not null)) continue;
            _watchers.RemoveAll(subscription =>
            {
                if (subscription.Menu != menu) return false;
                subscription.Watcher.Dispose();
                return true;
            });
            Subscribe(menu);
        }
        return full ? null : batch;
    }

    public void Dispose()
    {
        _calibration?.Dispose();
        foreach (var (_, watcher) in _watchers) watcher.Dispose();
        if (_catalog is not null)
        {
            Unsubscribe(() => _catalog.PackageInstalling -= Installing);
            Unsubscribe(() => _catalog.PackageUninstalling -= Uninstalling);
            Unsubscribe(() => _catalog.PackageUpdating -= Updating);
        }
        _events.Writer.TryComplete();

        static void Unsubscribe(Action remove)
        {
            try { remove(); }
            catch (Exception error) { Logger.Debug(error, "取消应用包事件订阅失败"); }
        }
    }
}
