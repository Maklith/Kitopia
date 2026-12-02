using Kitopia.Feature.Localization;
using System.Diagnostics;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Features.Services;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Abstractions.Shell;
using Kitopia.Desktop.Features.Indexing;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using Serilog;

namespace Kitopia.Desktop.Features.Search.Services;

public class SearchItemTool : ISearchItemTool
{
    private static ILogger Logger = LogManager.Logger.ForContext<SearchItemTool>();
    
    private IDesktopShell DesktopShell => ServiceManager.Services.GetRequiredService<IDesktopShell>();

    public void OpenFile(SearchViewItem? searchViewItem, params object[] inputValues)
    {
        if (searchViewItem is null) return;
        if (searchViewItem.ActionId is { Length: > 0 } actionId)
        {
            ServiceManager.Services.GetRequiredService<IActionRegistry>().ExecuteAsync(actionId,
                new ActionContext(ActionOrigin.Search, searchViewItem.ActionValues,
                    searchViewItem.ItemDisplayName)).AsTask().GetAwaiter().GetResult();
            return;
        }

        Logger.Debug(
            $"打开指定内容{searchViewItem.OnlyKey}_{searchViewItem.Arguments}_{searchViewItem.StartDirectory}");
        switch (searchViewItem.OnlyKey)
        {
            case "Math": break;
            default:
            {
                switch (searchViewItem.FileType)
                {
                    case FileType.UWP应用:
                        // "explorer.exe", $"shell:AppsFolder\{searchViewItem.OnlyKey}"
                        DesktopShell.Open("explorer.exe", $"shell:AppsFolder\\{searchViewItem.OnlyKey}");
                        break;
                    case FileType.自定义情景:
                        CustomScenarioManger.CustomScenarios
                            .FirstOrDefault(e => $"CustomScenario:{e.Uuid}" == searchViewItem.OnlyKey)
                            ?.Run(inputValues: inputValues);
                        break;
                    case FileType.便签:
                        ((ILabelWindowService)ServiceManager.Services.GetService(typeof(ILabelWindowService))!) 
                            .Show(searchViewItem.OnlyKey);
                        break;
                    case FileType.自定义:
                    case FileType.窗口:
                        throw new InvalidOperationException("搜索项未绑定统一动作。");
                    case FileType.命令:
                    {
                        Process.Start(new ProcessStartInfo
                        {
                            FileName = "cmd.exe",
                            Arguments = $"/c {searchViewItem.OnlyKey} & pause",
                            UseShellExecute = false,
                            CreateNoWindow = false
                        });
                        break;
                    }
                    case FileType.数学运算:
                    {
                        var thread = new Thread(() =>
                        {
                            var remove = searchViewItem.ItemDisplayName.Remove(0, 1);
                            ServiceManager.Services.GetService<IClipboardService>()!.SetText(remove);
                            ServiceManager.Services.GetService<IToastService>()!.Show("Kitopia",
                                Lang.Format("lang.kitopia.messages.calculation_result_value_copied_to_clipboard", remove));
                        });
                        thread.SetApartmentState(ApartmentState.STA);
                        thread.Start();
                        break;
                    }

                    case FileType.文件夹:
                    {
                        if (searchViewItem.Arguments == null)
                            DesktopShell.Open(searchViewItem.OnlyKey, "", 
                                searchViewItem.OnlyKey.Remove(searchViewItem.OnlyKey.LastIndexOf('\\'))); 
                        else
                            DesktopShell.Open(searchViewItem.OnlyKey, searchViewItem.Arguments,
                                searchViewItem.OnlyKey.Remove(searchViewItem.OnlyKey.LastIndexOf('\\')));

                        break;
                    }
                    default:
                        if (string.IsNullOrWhiteSpace(searchViewItem.LaunchPath))
                            DesktopShell.Open(searchViewItem.OnlyKey, searchViewItem.Arguments,
                                searchViewItem.StartDirectory);
                        else
                            DesktopShell.Open(searchViewItem.LaunchPath);
                        break;
                }
                RecordOpenTime(searchViewItem);
                return;
            }
        }
    }

   

    public void IgnoreItem(SearchViewItem? item)
    {
        if (item is null)
        {
            return;
        }

        if (!ConfigManger.Config.ignoreItems.Contains(item.OnlyKey, StringComparer.OrdinalIgnoreCase))
        {
            ConfigManger.Config.ignoreItems.Add(item.OnlyKey);
        }

        ConfigManger.Save();
        Task.Run(async () =>
        {
            try
            {
                var maintenance = ServiceManager.Services.GetService<IIndexMaintenanceService>();
                if (maintenance is not null)
                {
                    await maintenance.StopBackgroundIndexingAsync();
                }

                var index = ServiceManager.Services.GetRequiredService<IIndexService>();
                await index.RemoveIgnoredEntriesAsync();
                if (maintenance is not null)
                {
                    await maintenance.RefreshManagedFilesAsync();
                    await maintenance.RefreshEverythingFilesAsync();
                }
            }
            catch (Exception exception)
            {
                Logger.Warning(exception, "Failed to refresh index after ignoring {Path}.", item.OnlyKey);
            }
        });
    }

    public void OpenFolder(SearchViewItem? searchViewItem)
    {
        if (searchViewItem is null)
        {
            return;
        }

        Task.Run(() =>
        {
            Logger.Debug($"打开指定内容文件夹{searchViewItem.OnlyKey}_{searchViewItem.StartDirectory}");
            var path = searchViewItem.OnlyKey;
            
            DesktopShell.OpenFolderAndSelect(path);

            RecordOpenTime(searchViewItem);
        });
    }

    public void RunAsAdmin(SearchViewItem? item)
    {
        if (item is null)
        {
            return;
        }
        Task.Run(() =>
        {
            Logger.Debug("以管理员身份打开指定内容" + item?.OnlyKey);
            if (item is { FileType: FileType.UWP应用 })
                // "explorer.exe", $"shell:AppsFolder\{item.OnlyKey}!App"
                DesktopShell.RunAsAdmin("explorer.exe", $"shell:AppsFolder\\{item.OnlyKey}!App");
            else
                DesktopShell.RunAsAdmin(item.OnlyKey);

            RecordOpenTime(item);
        });
    }

    public void Star(SearchViewItem? item)
    {
        if (item is null || (!File.Exists(item.OnlyKey) && !Directory.Exists(item.OnlyKey))) return;

        Logger.Information("添加/移除收藏" + item.OnlyKey);
        item.IsStared = !item.IsStared;
        var target = Directory.Exists(item.OnlyKey)
            ? ConfigManger.Config.managedIndexDirectories
            : ConfigManger.Config.managedIndexFiles;
        if (item.IsStared)
        {
            if (!target.Contains(item.OnlyKey, StringComparer.OrdinalIgnoreCase)) target.Insert(0, item.OnlyKey);
        }
        else
        {
            RemoveManagedPath(ConfigManger.Config.managedIndexDirectories, item.OnlyKey);
            RemoveManagedPath(ConfigManger.Config.managedIndexFiles, item.OnlyKey);
        }

        ConfigManger.Save();
        _ = ServiceManager.Services.GetService<IIndexMaintenanceService>()?
            .RefreshManagedFilesAsync()
            .ContinueWith(task => Logger.Warning(task.Exception, "Failed to refresh managed files after starring {Path}.", item.OnlyKey),
                TaskContinuationOptions.OnlyOnFaulted);
    }

    private static void RemoveManagedPath(IList<string> paths, string path)
    {
        for (var index = paths.Count - 1; index >= 0; index--)
        {
            if (string.Equals(paths[index], path, StringComparison.OrdinalIgnoreCase)) paths.RemoveAt(index);
        }
    }

    public void Pin(SearchViewItem? item)
    {
        if (ConfigManger.Config.alwayShows.Contains(item.OnlyKey))
        {
            item.IsPined = false;
            ConfigManger.Config.alwayShows.Remove(item.OnlyKey);
        }
        else
        {
            item.IsPined = true;
            ConfigManger.Config.alwayShows.Insert(0, item.OnlyKey);
        }
           
        ConfigManger.Save();
    }

    public void OpenFolderInTerminal(SearchViewItem? item)
    {
        if (item is null)
        {
            return;
        }
        Task.Run(() =>
        {
            Logger.Debug("打开指定内容在终端中" + item.OnlyKey);
            var startInfo = new ProcessStartInfo
            {
                FileName = @"C:\Windows\System32\cmd.exe"
            };
            if (!File.Exists(@"C:\Windows\System32\cmd.exe"))
            {
                Logger.Debug("64");
                startInfo.FileName = @"C:\Windows\sysnative\cmd.exe";
            }

            if (item.FileType == FileType.文件夹) startInfo.WorkingDirectory = item.OnlyKey;

            if (item.FileType is FileType.文件 or FileType.Excel文档 or FileType.Word文档 or FileType.PDF文档 or FileType.PPT文档)
                startInfo.WorkingDirectory = item.OnlyKey[..item.OnlyKey.LastIndexOf('\\')];

            Process.Start(startInfo);

            RecordOpenTime(item);
        });
    }

    private static void RecordOpenTime(SearchViewItem item)
    {
        switch (item.FileType)
        {
            case FileType.文件夹:
            case FileType.应用程序:
            case FileType.UWP应用:
            case FileType.Word文档:
            case FileType.PPT文档:
            case FileType.Excel文档:
            case FileType.PDF文档:
            case FileType.图像:
            case FileType.文件:
            {
                if (ConfigManger.Config.lastOpens.ContainsKey(item.OnlyKey))
                {
                    ConfigManger.Config.lastOpens[item.OnlyKey].AccessTimes.Add(DateTime.Now);
                    ConfigManger.Config.lastOpens[item.OnlyKey].AccessTimes.RemoveAll(t => (DateTime.Now - t).TotalDays > 30);
                }
                else
                {
                    ConfigManger.Config.lastOpens.Add(item.OnlyKey,
                        new HistoryItem { AccessTimes = { DateTime.Now } });
                }

                break;
            }
                ;
        }
        ConfigManger.Save();
    }

    public void OpenSearchItemByOnlyKey(string onlyKey, params object[] inputValues)
    {
        if (ServiceManager.Services.GetRequiredService<IIndexService>()
            .TryGetValue(onlyKey, out var entry))
            OpenFile(entry.ToSearchViewItem(), inputValues);
    }
}
