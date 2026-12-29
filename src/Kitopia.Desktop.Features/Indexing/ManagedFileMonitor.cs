using System.Threading.Channels;
using Kitopia.Desktop.Features.Services;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Utils;

namespace Kitopia.Desktop.Features.Indexing;

/// <summary>Collects hints only. Discovery rechecks scope and disk state when the batch actually runs.</summary>
internal sealed class ManagedFileMonitor : IDisposable
{
    internal const int Capacity = 4096;
    private readonly Channel<string> _events = Channel.CreateBounded<string>(Capacity);
    private readonly List<FileSystemWatcher> _watchers = [];
    private string[] _missing = [];
    private string[] _active = [];
    private KitopiaConfig? _config;
    private int _rescan;

    // Called under the discovery gate, before enumeration so changes during a scan are not lost.
    internal void UpdateRoots(KitopiaConfig config)
    {
        Volatile.Write(ref _config, config);
        var ignored = IndexService.GetIgnoredPathSnapshot(config);
        var roots = ManagedFileDiscovery.Roots(config).Where(root => !IndexService.IsIgnoredPath(root, ignored))
            .OrderBy(root => root.Length).ToArray();
        var files = config.managedIndexFiles.Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(Path.GetFullPath).Where(path => !IndexService.IsIgnoredPath(path, ignored))
            .ToHashSet(IndexService.EntryKeyComparer);
        var directories = new List<string>();
        var missing = new List<string>();
        foreach (var watcher in _watchers) watcher.Dispose();
        _watchers.Clear();
        foreach (var root in roots)
        {
            if (directories.Any(parent => IndexService.IsSameOrDescendantPath(root, parent))) continue;
            directories.Add(root);
            Subscribe(root, true, null, missing);
        }
        foreach (var parent in files.Select(Path.GetDirectoryName).OfType<string>().Distinct(IndexService.EntryKeyComparer))
        {
            if (!directories.Any(root => IndexService.IsSameOrDescendantPath(parent, root)))
                Subscribe(parent, false, files, missing);
        }
        Volatile.Write(ref _missing, missing.ToArray());
        Volatile.Write(ref _active, _watchers.Select(watcher => watcher.Path).Distinct(IndexService.EntryKeyComparer).ToArray());
    }

    private void Subscribe(string root, bool recursive, HashSet<string>? files, List<string> missing)
    {
        try
        {
            if (!Directory.Exists(root))
            {
                missing.Add(root);
                return;
            }
            var watcher = new FileSystemWatcher(root)
            {
                IncludeSubdirectories = recursive,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size
            };
            _watchers.Add(watcher);
            watcher.Created += Changed;
            watcher.Changed += Changed;
            watcher.Deleted += Changed;
            watcher.Renamed += (_, args) => { Enqueue(args.OldFullPath); Enqueue(args.FullPath); };
            watcher.Error += Rescan;
            watcher.EnableRaisingEvents = true;
            if (!recursive) return;
            // Directory moves can change thousands of children without any per-file notifications.
            var directoryWatcher = new FileSystemWatcher(root)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.DirectoryName
            };
            _watchers.Add(directoryWatcher);
            directoryWatcher.Created += DirectoryChanged;
            directoryWatcher.Deleted += DirectoryChanged;
            directoryWatcher.Renamed += DirectoryChanged;
            directoryWatcher.Error += Rescan;
            directoryWatcher.EnableRaisingEvents = true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or PlatformNotSupportedException)
        {
            LogManager.Logger.Warning(error, "Cannot monitor {Root}; using periodic file discovery.", root);
        }

        void DirectoryChanged(object sender, FileSystemEventArgs args)
        {
            if (args is RenamedEventArgs renamed) Enqueue(renamed.OldFullPath + Path.DirectorySeparatorChar);
            Enqueue(args.FullPath + Path.DirectorySeparatorChar);
        }
        void Changed(object sender, FileSystemEventArgs args) => Enqueue(args.FullPath);
        void Enqueue(string path)
        {
            if (files is null || files.Contains(path)) Retry(path);
        }
    }

    private void Rescan(object? sender, EventArgs args) => Interlocked.Exchange(ref _rescan, 1);

    internal void Retry(string path)
    {
        if (!_events.Writer.TryWrite(path)) Rescan(null, EventArgs.Empty);
    }

    // A non-null second argument requests reconciliation, carrying unsettled files and directory hints.
    internal async Task WatchAsync(Action<IReadOnlyCollection<string>, HashSet<string>?> queue, CancellationToken token)
    {
        using var clock = new PeriodicTimer(TimeSpan.FromSeconds(1));
        var pending = new Dictionary<string, (long Due, long Size, long Written)>(IndexService.EntryKeyComparer);
        var directories = new HashSet<string>(IndexService.EntryKeyComparer);
        var previous = DateTime.UtcNow;
        var nextScan = previous.AddMinutes(30);
        var checkRoots = previous.AddSeconds(30);
        long scanDue = 0;
        while (await clock.WaitForNextTickAsync(token))
        {
            var now = DateTime.UtcNow;
            var tick = Environment.TickCount64;
            if (now >= nextScan || now - previous > TimeSpan.FromSeconds(30) || now < previous)
                scanDue = tick;
            previous = now;
            if (now >= checkRoots)
            {
                checkRoots = now.AddSeconds(30);
                if (Volatile.Read(ref _missing).Any(Directory.Exists) || Volatile.Read(ref _active).Any(root => !Directory.Exists(root)))
                    scanDue = tick;
            }
            var config = Volatile.Read(ref _config);
            if (config is null) continue;
            if (_events.Reader.TryPeek(out _))
            {
                try
                {
                    var ignored = IndexService.GetIgnoredPathSnapshot(config);
                    var files = config.managedIndexFiles.Where(path => !string.IsNullOrWhiteSpace(path))
                        .Select(Path.GetFullPath).ToHashSet(IndexService.EntryKeyComparer);
                    for (var i = 0; i < Capacity && _events.Reader.TryRead(out var path); i++)
                    {
                        if (IndexService.IsIgnoredPath(path, ignored)) continue;
                        if (Path.EndsInDirectorySeparator(path))
                        {
                            if (IndexService.ShouldAutomaticallyIndexFile(Path.Combine(path, "probe"), false, ignored, config))
                            {
                                if (directories.Count < Capacity && Directory.Exists(path)) directories.Add(path);
                                Interlocked.Exchange(ref _rescan, 1);
                            }
                            continue;
                        }
                        if (!files.Contains(path) && !IndexService.ShouldAutomaticallyIndexFile(path, true, ignored, config)) continue;
                        if (IndexService.EntryKeyComparer.Equals(Path.GetDirectoryName(path), KitopiaPaths.AppRoot)
                            && Path.GetFileName(path).StartsWith("index.db", StringComparison.OrdinalIgnoreCase)) continue;
                        // Overwriting a dictionary value keeps the old key spelling on Windows.
                        pending.Remove(path);
                        if (pending.Count >= Capacity) { Interlocked.Exchange(ref _rescan, 1); break; }
                        pending[path] = (tick + 2000, -1, 0);
                    }
                }
                catch (Exception error) when (error is InvalidOperationException or ArgumentException or IOException or NotSupportedException)
                {
                    // Configuration collections can be edited on the settings page while hints are drained.
                    Interlocked.Exchange(ref _rescan, 1);
                }
            }
            if (Interlocked.Exchange(ref _rescan, 0) != 0 && scanDue == 0) scanDue = tick + 3000;
            var rescan = scanDue != 0 && tick >= scanDue;
            if (!rescan && pending.Count == 0) continue;
            var ready = new List<string>();
            foreach (var (path, state) in pending)
            {
                if (state.Due > tick) continue;
                token.ThrowIfCancellationRequested();
                try
                {
                    var info = new FileInfo(path);
                    // Give a removed path the same settling interval as its rename destination.
                    if (!info.Exists && state.Size == -1)
                    {
                        pending[path] = (tick + 900, -2, 0);
                        continue;
                    }
                    if (info.Exists && (info.Attributes & FileAttributes.ReparsePoint) == 0)
                    {
                        if (info.Length != state.Size || info.LastWriteTimeUtc.Ticks != state.Written)
                        {
                            pending[path] = (tick + 900, info.Length, info.LastWriteTimeUtc.Ticks);
                            continue;
                        }
                        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                    }
                    ready.Add(path);
                    pending.Remove(path);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    pending[path] = (tick + 5000, -1, 0);
                }
            }
            if (rescan)
            {
                scanDue = 0;
                nextScan = now.AddMinutes(30);
                // A scan must not consume hints: even unchanged size and mtime can hide a replacement.
                directories.UnionWith(pending.Keys);
                queue(ready, directories);
                directories = new HashSet<string>(IndexService.EntryKeyComparer);
            }
            else if (ready.Count > 0) queue(ready, null);
        }
    }

    public void Dispose()
    {
        foreach (var watcher in _watchers) watcher.Dispose();
        _watchers.Clear();
    }
}
