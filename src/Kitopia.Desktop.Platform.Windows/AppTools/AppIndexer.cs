using System.Text;
using Kitopia.Desktop.Abstractions.Shell;
using Kitopia.Desktop.Features.Indexing;
using Kitopia.Desktop.Features.Search;
using Kitopia.Desktop.Features.Services;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Platform.Windows.Everything;
using Kitopia.Feature.Localization;
using PluginCore.Notifications;
using Serilog;
using Vanara.PInvoke;
using Vanara.Windows.Shell;
using File = System.IO.File;

namespace Kitopia.Desktop.Platform.Windows.AppTools;

public sealed class AppIndexer : IApplicationIndexer
{
    private static readonly ILogger Logger = LogManager.Logger.ForContext(typeof(AppIndexer));
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly INotificationService _notifications;
    private readonly bool _includeSystemApps;
    private readonly StartMenu[] _menus;
    private readonly HashSet<string> _reportedInvalid = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, List<SearchEntry>> _packages = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, SearchEntry> _controlPanel = new(StringComparer.OrdinalIgnoreCase);

    public AppIndexer(INotificationService notifications) : this(notifications,
        [Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms, Environment.SpecialFolderOption.DoNotVerify),
         Environment.GetFolderPath(Environment.SpecialFolder.Programs, Environment.SpecialFolderOption.DoNotVerify)], true)
    {
    }

    internal AppIndexer(INotificationService notifications, IEnumerable<string> roots, bool includeSystemApps)
    {
        _notifications = notifications;
        _includeSystemApps = includeSystemApps;
        _menus = roots.Where(root => !string.IsNullOrWhiteSpace(root)).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(root => new StartMenu(root)).ToArray();
    }

    internal static void AutoStartEverything(IIndexService index, IDesktopShell shell, INotificationService notifications)
    {
        if (ConfigManger.Config.autoStartEverything)
        {
            if (string.IsNullOrWhiteSpace(ConfigManger.Config.everythingOnlyKey))
                foreach (var (key, _) in index.GetEntriesSnapshot())
                    if (key.Contains("Everything.exe"))
                    {
                        ConfigManger.Config.everythingOnlyKey = key;
                        ConfigManger.Save();
                        break;
                    }

            if (index.TryGetValue(ConfigManger.Config.everythingOnlyKey, out var entry))
            {
                if (!EverythingClient.IsAvailable())
                {
                    var 程序名称 = "noUAC.Everything";
                    if (!File.Exists(
                            $"{AppDomain.CurrentDomain.BaseDirectory}noUAC{Path.DirectorySeparatorChar}{程序名称}.lnk"))
                    {
                        _ = notifications.NotifyAsync(new NotificationMessage
                        {
                            Title = Lang.Get("lang.kitopia.kitopia_notice"),
                            Body = $"Kitopia即将使用任务计划来创建绕过UAC启动Everything的快捷方式\n需要确认UAC权限\n按下取消则关闭自动启动功能\n路径:{AppDomain.CurrentDomain.BaseDirectory}noUAC{Path.DirectorySeparatorChar}{程序名称}.lnk",
                            Severity = NotificationSeverity.Warning,
                            Duration = null,
                            IsDismissible = false,
                            Actions =
                            [
                                new NotificationAction
                                {
                                    Label = Lang.Get("lang.kitopia.ok"),
                                    IsPrimary = true,
                                    Callback = () =>
                                    {
                                        Directory.CreateDirectory(AppDomain.CurrentDomain.BaseDirectory + "noUAC");
                                        var tempFileName =
                                            $"{AppDomain.CurrentDomain.BaseDirectory}noUAC{Path.DirectorySeparatorChar}{程序名称}.xml";
                                        var xmlText =
                                            $"<?xml version=\"1.0\" encoding=\"UTF-16\"?>\n<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\n  <Triggers />\n  <Principals>\n    <Principal id=\"Author\">\n      <LogonType>InteractiveToken</LogonType>\n      <RunLevel>HighestAvailable</RunLevel>\n    </Principal>\n  </Principals>\n  <Settings>\n    <MultipleInstancesPolicy>Parallel</MultipleInstancesPolicy>\n    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>\n    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>\n    <AllowHardTerminate>false</AllowHardTerminate>\n    <StartWhenAvailable>false</StartWhenAvailable>\n    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>\n    <IdleSettings>\n      <StopOnIdleEnd>false</StopOnIdleEnd>\n      <RestartOnIdle>false</RestartOnIdle>\n    </IdleSettings>\n    <AllowStartOnDemand>true</AllowStartOnDemand>\n    <Enabled>true</Enabled>\n    <Hidden>false</Hidden>\n    <RunOnlyIfIdle>false</RunOnlyIfIdle>\n    <WakeToRun>false</WakeToRun>\n    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>\n    <Priority>7</Priority>\n  </Settings>\n  <Actions Context=\"Author\">\n    <Exec>{Environment.NewLine}      <Command>\"{entry.OnlyKey}\"</Command>{Environment.NewLine}      <Arguments>-startup</Arguments>{Environment.NewLine}    </Exec>\n  </Actions>\n</Task>";
                                        File.WriteAllText(tempFileName, xmlText, Encoding.Unicode);

                                        shell.RunAsAdmin("schtasks.exe",
                                            $"/create /tn \"{程序名称}\" /xml \"{tempFileName}\"");
                                        var shellLink = ShellLink.Create(
                                            $"{AppDomain.CurrentDomain.BaseDirectory}noUAC\\{程序名称}.lnk",
                                            "schtasks.exe", null, null, $"/run /tn \"{程序名称}\"");
                                        shellLink.IconLocation = new IconLocation(entry.OnlyKey, 0);

                                        Thread.Sleep(200);
                                        File.Delete(tempFileName);
                                        Logger.Debug("创建Everything的noUAC任务计划完成");
                                        shell.Open(
                                            $"{AppDomain.CurrentDomain.BaseDirectory}noUAC{Path.DirectorySeparatorChar}{程序名称}.lnk");
                                    }
                                },
                                new NotificationAction
                                {
                                    Label = Lang.Get("lang.kitopia.cancel"),
                                    Callback = () =>
                                    {
                                        Logger.Debug("关闭自动启动Everything功能");
                                        ConfigManger.Config.autoStartEverything = false;
                                        ConfigManger.Save();
                                    }
                                }
                            ]
                        });
                    }
                    else

                    {
                        shell.Open(
                            $"{AppDomain.CurrentDomain.BaseDirectory}noUAC{Path.DirectorySeparatorChar}{程序名称}.lnk");
                    }
                }
            }
        }
    }

    public Task RefreshAsync(Func<IEnumerable<SearchEntry>, CancellationToken, Task> publish, CancellationToken cancellationToken) =>
        RunExclusiveAsync(() => RefreshAsync(publish, null, cancellationToken), cancellationToken);

    public async Task WatchAsync(Func<IEnumerable<SearchEntry>, CancellationToken, Task> publish, CancellationToken cancellationToken)
    {
        using var watch = new ApplicationWatch(_menus, _includeSystemApps);
        // Take the gate before yielding so a following initial refresh cannot outrun subscription.
        await RunExclusiveAsync(() =>
        {
            watch.Start();
            return Task.CompletedTask;
        }, cancellationToken).ConfigureAwait(false);
        while (true)
        {
            var changes = await watch.NextAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await RunExclusiveAsync(() => RefreshAsync(publish, changes, cancellationToken), cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                Logger.Warning(exception, "自动更新应用索引失败，将在下次校准时重试");
            }
        }
    }

    private async Task RunExclusiveAsync(Func<Task> action, CancellationToken cancellationToken)
    {
        await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await Task.Run(action, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    private async Task RefreshAsync(Func<IEnumerable<SearchEntry>, CancellationToken, Task> publish,
        ApplicationWatch.Batch? changes, CancellationToken cancellationToken)
    {
        if (_includeSystemApps && (changes is null || changes.Packages))
        {
            try
            {
                _packages = UwpTools.GetAll(_packages, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                Logger.Warning(exception, "枚举当前用户的已安装应用包失败，保留现有索引");
            }
        }

        if (_includeSystemApps && changes is null)
        {
            try
            {
                _controlPanel = ControlPanelTools.GetAll(_controlPanel, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                Logger.Warning(exception, "枚举控制面板项失败，保留现有索引");
            }
        }

        var invalidShortcuts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var menu in _menus)
        {
            List<string>? paths = null;
            if (changes is not null && !changes.Paths.TryGetValue(menu, out paths)) continue;
            menu.Refresh(paths, invalidShortcuts, cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var entries = _packages.Values.SelectMany(items => items).Concat(_controlPanel.Values)
            .Concat(_menus.SelectMany(menu => menu.Entries)).DistinctBy(entry => entry.OnlyKey, StringComparer.OrdinalIgnoreCase);
        await publish(entries, cancellationToken);

        // Notification callbacks may outlive a refresh; only act on the paths shown in this prompt.
        invalidShortcuts.ExceptWith(_reportedInvalid);
        if (invalidShortcuts.Count != 0)
        {
            _reportedInvalid.UnionWith(invalidShortcuts);
            var c = new StringBuilder("检测到多个无效的快捷方式\n需要Kitopia帮你清理吗?(该功能每个错误快捷方式只提示一次)\n以下为无效的快捷方式列表:\n");
            foreach (var s in invalidShortcuts) c.AppendLine(s);

            Logger.Debug(c.ToString());
            _ = _notifications.NotifyAsync(new NotificationMessage
            {
                Title = Lang.Get("lang.kitopia.kitopia_suggestion"),
                Body = c.ToString(),
                Severity = NotificationSeverity.Warning,
                Duration = null,
                Actions =
                [
                    new NotificationAction
                    {
                        Label = Lang.Get("lang.kitopia.ok"),
                        IsPrimary = true,
                        Callback = () =>
                        {
                            foreach (var s in invalidShortcuts)
                            {
                                Logger.Debug($"删除无效快捷方式:{s}");
                                try
                                {
                                    StartMenu.ReadShortcut(s, out var stillMissing);
                                    if (stillMissing) File.Delete(s);
                                }
                                catch (Exception)
                                {
                                    Logger.Debug($"添加无效快捷方式记录:{s}");
                                    ConfigManger.Config.errorLnk.Add(s);
                                    ConfigManger.Save();
                                }
                            }
                        }
                    },
                    new NotificationAction
                    {
                        Label = Lang.Get("lang.kitopia.cancel"),
                        Callback = () =>
                        {
                            foreach (var s in invalidShortcuts)
                            {
                                Logger.Debug($"添加无效快捷方式记录:{s}");
                                ConfigManger.Config.errorLnk.Add(s);
                                ConfigManger.Save();
                            }

                            Logger.Debug("取消删除无效快捷方式");
                        }
                    }
                ]
            });
        }
    }

    internal static bool IsWindowsInstallerShortcut(string shortcutPath, string? targetPath)
    {
        return IsAdvertisedShortcut(shortcutPath) || IsWindowsInstallerCachePath(targetPath);
    }

    internal static bool IsWindowsInstallerCachePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        var windowsDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (string.IsNullOrWhiteSpace(windowsDirectory))
            return false;

        try
        {
            var installerDirectory = Path.GetFullPath(Path.Combine(windowsDirectory, "Installer"))
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return Path.GetFullPath(path).StartsWith(installerDirectory, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static bool IsAdvertisedShortcut(string shortcutPath)
    {
        var productCode = new StringBuilder(Msi.MAX_GUID_CHARS + 1);
        var featureId = new StringBuilder(Msi.MAX_FEATURE_CHARS + 1);
        var componentCode = new StringBuilder(Msi.MAX_GUID_CHARS + 1);

        return Msi.MsiGetShortcutTarget(shortcutPath, productCode, featureId, componentCode) == 0;
    }
}
