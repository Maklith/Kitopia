#region

using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Kitopia.Desktop.Features.Services;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.Services.Plugin;
using Kitopia.Desktop.Features.UI.UiControls.Plugin;
using Serilog;
using Ursa.Controls;
using PluginInfoUiHelper = Kitopia.Desktop.Features.Services.Plugin.PluginInfoUiHelper;

#endregion

namespace Kitopia.Desktop.Features.ViewModel.Pages.plugin;

public partial class PluginManagerPageViewModel : ObservableRecipient
{
    private static ILogger Logger = LogManager.Logger.ForContext<PluginManagerPageViewModel>();
    public ObservableCollection<PluginInfoUiHelper> Items { get; } = new();

    private readonly IDesktopLifetime? _lifetime;
    private readonly INavigationService? _navigation;

    public PluginManagerPageViewModel(IDesktopLifetime? lifetime = null, INavigationService? navigation = null)
    {
        _lifetime = lifetime;
        _navigation = navigation;
        RefreshItems();
        WeakReferenceMessenger.Default.Register<PluginsReloaded>(this, static (recipient, _) =>
        {
            var viewModel = (PluginManagerPageViewModel)recipient;
            if (Dispatcher.UIThread.CheckAccess()) viewModel.RefreshItems();
            else Dispatcher.UIThread.Post(viewModel.RefreshItems);
        });
        WeakReferenceMessenger.Default.Register<PluginDownloadProgress>(this, static (recipient, progress) =>
        {
            var viewModel = (PluginManagerPageViewModel)recipient;
            if (progress.IsDownloading)
            {
                if (viewModel.Items.Any(item => item.PluginBaseInfo.NameSign == progress.PluginInfo.NameSign)) return;
                viewModel.Items.Add(new PluginInfoUiHelper { PluginBaseInfo = progress.PluginInfo, IsLocal = true });
            }
            else viewModel.RefreshItems();
        });
    }

    private void RefreshItems()
    {
        var installed = PluginManager.GetPluginLocalInfos().OrderBy(info => info.ToPlgString()).ToArray();
        foreach (var obsolete in Items.Where(item => !installed.Any(info => info.ToPlgString() == item.PluginBaseInfo.NameSign) &&
                                                    !item.IsDownloading).ToArray())
        {
            Items.Remove(obsolete);
            obsolete.Dispose();
        }
        foreach (var info in installed)
        {
            var item = Items.FirstOrDefault(item => item.PluginBaseInfo.NameSign == info.ToPlgString());
            if (item is not null)
            {
                item.PluginLocalInfo = info;
                item.PluginBaseInfo = info.PluginBaseInfo;
                continue;
            }
            Items.Add(new PluginInfoUiHelper { PluginBaseInfo = info.PluginBaseInfo, PluginLocalInfo = info, IsLocal = true });
        }
        foreach (var progress in PluginManager.Downloads.Values)
        {
            if (Items.Any(item => item.PluginBaseInfo.NameSign == progress.PluginInfo.NameSign)) continue;
            Items.Add(new PluginInfoUiHelper { PluginBaseInfo = progress.PluginInfo, IsLocal = true });
        }
    }

    [RelayCommand]
    private async Task RestartApp()
    {
        if (_lifetime is not null) await _lifetime.RestartAsync();
    }

    [RelayCommand]
    private void Delete(PluginInfoUiHelper pluginInfoEx)
    {
        if (pluginInfoEx.PluginLocalInfo is { } local) PluginManager.DeletePlugin(local);
    }

    [RelayCommand]
    public async Task Switch(PluginInfoUiHelper pluginInfoUi)
    {
        if (pluginInfoUi.PluginLocalInfo is not { } pluginInfoEx) return;
        Logger.Debug(pluginInfoEx.IsEnabled.ToString());
        if (pluginInfoEx.IsEnabled)
            //卸载插件
            PluginManager.DisablePlugin(pluginInfoEx);
        else
            //加载插件
            //Plugin.NewPlugin(pluginInfoEx.Path, out var weakReference);
            await PluginManager.EnablePluginAsync(pluginInfoEx.ToPlgString());

        Logger.Debug(pluginInfoEx.IsEnabled.ToString());
    }

    [RelayCommand]
    public async Task Update(PluginInfoUiHelper pluginInfoEx)
    {
        await PluginManager.Update(pluginInfoEx.PluginBaseInfo.NameSign);
    }


    [RelayCommand]
    public void ToPluginSettingPage(PluginInfoUiHelper pluginInfoEx)
    {
        if (pluginInfoEx.PluginLocalInfo?.IsEnabled != true) return;

        _navigation?.Navigate(
            "plugin/settings/select",
            new Dictionary<string, object?>
            {
                ["pluginInfo"] = pluginInfoEx.PluginLocalInfo.ToPlgString()
            });
    }

    [RelayCommand]
    private async Task ShowPluginVersionInfo(Control control)
    {
    }

    [RelayCommand]
    private async Task ShowPluginDetail(PluginInfoUiHelper pluginInfoUiHelper)
    {
        var overlayDialogOptions = new OverlayDialogOptions
        {
            CanLightDismiss = true,
            CanDragMove = false,
            IsCloseButtonVisible = false,
        };
        await OverlayDialog.ShowCustomAsync<PluginDetail, PluginDetailViewModel, object>(
            new PluginDetailViewModel(pluginInfoUiHelper), "LocalHost", overlayDialogOptions);
    }
}
