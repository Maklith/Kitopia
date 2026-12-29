using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;
using Kitopia.Desktop.Features.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;

namespace Kitopia.Desktop.Features.Services.Plugin;

public partial class PluginLocalInfo : ObservableObject
{
    public PluginBaseInfo PluginBaseInfo { set; get; }
    // Scenario metadata can exist without an installation. Only discovered plugins have local paths.
    private string? _fullPath;
    private string? _path;

    [JsonIgnore]
    public string FullPath
    {
        get => _fullPath ?? throw new InvalidOperationException($"插件 {ToPlgString()} 缺少入口路径。");
        set => _fullPath = value;
    }

    [JsonIgnore]
    public string Path
    {
        get => _path ?? throw new InvalidOperationException($"插件 {ToPlgString()} 缺少安装目录。");
        set => _path = value;
    }

    [JsonIgnore] public IReadOnlyList<string> SupportedPlatforms { set; get; } = [];
    [JsonIgnore] public bool IsPlatformCompatible { set; get; } = true;
    [JsonIgnore] public string? HostCompatibilityError { get; init; }
    [JsonIgnore] public bool IsCompatible => IsPlatformCompatible && HostCompatibilityError is null;
    public bool IsEnabled => ServiceManager.Services is { } services &&
                             services.GetService<ICustomScenarioPluginIntegration>()?
                                 .IsPluginEnabled(PluginBaseInfo.NameSign) == true;
    [JsonIgnore] [ObservableProperty] public bool unloadFailed;
    [JsonIgnore] [ObservableProperty] public bool loadFailed;
    [JsonIgnore] [ObservableProperty] public string? loadFailedReason;

    public void NotifyStatusChanged()
    {
        OnPropertyChanged(nameof(IsEnabled));
        OnPropertyChanged(nameof(LoadFailed));
        OnPropertyChanged(nameof(LoadFailedReason));
    }

    public string ToPlgString()
    {
        return PluginBaseInfo.ToPlgString();
    }

    public override string ToString()
    {
        return ToPlgString();
    }
}
