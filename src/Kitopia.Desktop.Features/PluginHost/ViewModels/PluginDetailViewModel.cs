using Avalonia.Controls.Notifications;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Irihi.Avalonia.Shared.Contracts;
using Kitopia.Feature.Localization;
using Kitopia.Desktop.Features.Services.Plugin;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginInfoUiHelper = Kitopia.Desktop.Features.Services.Plugin.PluginInfoUiHelper;

namespace Kitopia.Desktop.Features.ViewModel.Pages.plugin;

public partial class PluginDetailViewModel : ObservableObject, IDialogContext
{
    public PluginInfoUiHelper? PluginInfo { get; init; }
    private readonly Action<string>? _onSearchAuthor;

    public void Close()
    {
        RequestClose?.Invoke(this, null);
    }

    public event EventHandler<object?>? RequestClose;

    [RelayCommand]
    public void CloseDialog()
    {
        Close();
    }

    [ObservableProperty]
    private bool _isInstalling;

    public PluginDetailViewModel(PluginInfoUiHelper pluginStr, Action<string>? onSearchAuthor = null)
    {
        PluginInfo = pluginStr;
        _onSearchAuthor = onSearchAuthor;
    }

    [RelayCommand]
    private void SearchAuthor(object? parameter)
    {
        var authorIdentifier = !string.IsNullOrWhiteSpace(PluginInfo?.OnlinePluginInfo?.AuthorUserName)
            ? PluginInfo.OnlinePluginInfo.AuthorUserName
            : PluginInfo?.AuthorName;

        if (string.IsNullOrWhiteSpace(authorIdentifier)) return;

        Close();

        _onSearchAuthor?.Invoke(authorIdentifier);
    }

    [RelayCommand]
    private async Task InstallVersion(VersionDetail? versionDetail)
    {
        if (versionDetail is null || PluginInfo is null || !versionDetail.CanDownloadOnCurrentPlatform) return;
        var version = versionDetail.Version;
        if (string.IsNullOrWhiteSpace(version)) return;

        IsInstalling = true;
        try
        {
            var success = await PluginManager.DownloadPluginAndEnable(PluginInfo.PluginBaseInfo.NameSign, version);
            var notifications = ServiceManager.Services.GetService<PluginCore.Notifications.INotificationService>();
            if (success)
            {
                if (notifications != null)
                {
                    await notifications.NotifyAsync(
                        Lang.Get("lang.kitopia.plugin_installed"),
                        Lang.Format("lang.kitopia.value_value_installed_and_enabled", PluginInfo.PluginBaseInfo.Name, version),
                        PluginCore.Notifications.NotificationSeverity.Success);
                }
            }
            else
            {
                if (notifications != null)
                {
                    await notifications.NotifyAsync(
                        Lang.Get("lang.kitopia.plugin_installation_failed"),
                        Lang.Format("lang.kitopia.cannot_download_or_install_value_value", PluginInfo.PluginBaseInfo.Name, version),
                        PluginCore.Notifications.NotificationSeverity.Warning);
                }
            }
        }
        finally
        {
            IsInstalling = false;
        }
    }
}
