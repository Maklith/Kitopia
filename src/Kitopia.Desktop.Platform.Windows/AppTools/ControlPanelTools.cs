// Author: liaom
// SolutionName: Kitopia
// ProjectName: Kitopia.Desktop.Platform.Windows
// FileName:ControlPanelTools.cs
// Date: 2025/09/12 09:09
// FileEffect:

using System.Text;
using Kitopia.Desktop.Features.Services;
using Kitopia.Desktop.Features.Search;
using Microsoft.Win32;
using PluginCore;
using Vanara.PInvoke;

namespace Kitopia.Desktop.Platform.Windows.AppTools;

public class ControlPanelTools
{
    internal static Dictionary<string, SearchEntry> GetAll(
        IReadOnlyDictionary<string, SearchEntry> previous, CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, SearchEntry>(StringComparer.OrdinalIgnoreCase);
        using var reg = Registry.LocalMachine.OpenSubKey(
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\ControlPanel\NameSpace")
            ?? throw new IOException("Control Panel namespace is unavailable.");
        foreach (var subKeyName in reg.GetSubKeyNames())
        {
            if (subKeyName == "DelegateFolders")
            {
                continue;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var onlyKey = $"shell:::{subKeyName}";
            try
            {
                using var reg2 = Registry.ClassesRoot.OpenSubKey($"CLSID\\{subKeyName}");
                if (reg2 is null) continue;
                var localizedString = (string?)reg2.GetValue("LocalizedString");

                var appContainer = new StringBuilder(512);
                ShlwApi.SHLoadIndirectString(localizedString ?? (string?)reg2.GetValue("") ?? subKeyName, appContainer,
                    (uint)appContainer.Capacity, IntPtr.Zero).ThrowIfFailed();
                using var icon = reg2.OpenSubKey("DefaultIcon");
                result[onlyKey] = new SearchEntry
                {
                    DisplayName = appContainer.ToString(),
                    OnlyKey = onlyKey,
                    FileType = FileType.控制面板,
                    IconPath = Environment.ExpandEnvironmentVariables((string?)icon?.GetValue("") ?? "")
                };
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                if (previous.TryGetValue(onlyKey, out var cached)) result[onlyKey] = cached;
                LogManager.Logger.ForContext<ControlPanelTools>().Warning(e, "获取控制面板项 {Key} 时出现错误", onlyKey);
            }
        }

        return result;
    }
}
