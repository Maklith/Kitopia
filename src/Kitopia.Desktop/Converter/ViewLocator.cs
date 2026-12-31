using System;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.ViewModel.Pages.plugin;
using Kitopia.Desktop.Pages;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;

namespace Kitopia.Desktop.Converter;

public class ViewLocator : IValueConverter
{
    private string? _currentPageKey;
    private UserControl? _currentPage;

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not (null or string)) return BindingOperations.DoNothing;
        return GetPage(value as string ?? "home");
    }

    internal UserControl? GetPage(string targetKey, bool routeChanged = false)
    {
        // A → B → A may reuse the same settings view, but must still apply the explicit field request.
        if (_currentPage is not null && string.Equals(_currentPageKey, targetKey, StringComparison.Ordinal)
            && !(routeChanged && targetKey.StartsWith("settings/field/", StringComparison.Ordinal)))
        {
            return _currentPage;
        }

        var nextPage = ResolvePage(targetKey);
        if (!ReferenceEquals(_currentPage, nextPage)) Clear();
        _currentPageKey = targetKey;
        _currentPage = nextPage;

        return nextPage;
    }

    internal void Clear()
    {
        if (_currentPage is null) return;
        var page = _currentPage;
        var disposeDataContext = _currentPageKey != "device/chat";
        _currentPage = null;
        _currentPageKey = null;
        DisposePage(page, disposeDataContext);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        BindingOperations.DoNothing;

    private static UserControl? ResolvePage(string args)
    {
        var services = ServiceManager.RequiredServices;
        switch (args)
        {
            case "home":
                return services.GetKeyedService<UserControl>("HomePage");
            case "onboarding":
                return services.GetRequiredKeyedService<Func<UserControl>>("OnboardingPage")();
            case "market":
                return services.GetKeyedService<UserControl>("MarketPage");
            case "plugin":
                return services.GetKeyedService<UserControl>("PluginManagerPage");
            case "scenario":
                return services.GetKeyedService<UserControl>("CustomScenariosManagerPage");
            case "hotkey":
                return services.GetKeyedService<UserControl>("HotKeyManagerPage");
            case "onnx/model-manager":
                return services.GetKeyedService<UserControl>("OnnxModelManagerPage");
            case "downloads":
                return services.GetKeyedService<UserControl>("DownloadCenterPage");
            case "index/status":
                return services.GetKeyedService<UserControl>("IndexStatusPage");
            case "device/chat":
                return services.GetKeyedService<UserControl>("DeviceChatPage");
            case "settings":
            {
                var settingPage = services.GetRequiredService<SettingPage>();
                settingPage.LoadAllConfigs();
                return settingPage;
            }
            default:
            {
                if (args.StartsWith("plugin/settings/select/"))
                {
                    var keyedService = services.GetRequiredKeyedService<UserControl>("PluginSettingSelectPage");
                    if (keyedService.DataContext is not PluginSettingViewModel viewModel) return null;
                    viewModel.LoadByPluginInfo(args["plugin/settings/select/".Length..]);
                    return keyedService;
                }

                if (args.StartsWith("plugin/settings/detail/"))
                {
                    var settingPage = services.GetRequiredService<SettingPage>();
                    if (ConfigManger.AllConfigs.TryGetValue(args["plugin/settings/detail/".Length..], out var config))
                        settingPage.ChangeConfig(config);

                    return settingPage;
                }

                if (args.StartsWith("settings/field/", StringComparison.Ordinal))
                {
                    var settingPage = services.GetRequiredService<SettingPage>();
                    settingPage.LoadAllConfigs(args["settings/field/".Length..]);
                    return settingPage;
                }

                return null;
            }
        }
    }

    private static void DisposePage(UserControl page, bool disposeDataContext)
    {
        var dataContext = page.DataContext;

        // The desktop chat view model belongs to the app session, not to an individual view.
        if (disposeDataContext)
        {
            TryDispose(dataContext);
        }

        if (!ReferenceEquals(page, dataContext))
        {
            TryDispose(page);
        }
    }

    private static void TryDispose(object? instance)
    {
        switch (instance)
        {
            case null:
                return;
            case IAsyncDisposable asyncDisposable:
                asyncDisposable.DisposeAsync().AsTask().GetAwaiter().GetResult();
                return;
            case IDisposable disposable:
                disposable.Dispose();
                return;
        }
    }
}
