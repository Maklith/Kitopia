using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Kitopia.Desktop.Features.Services;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Pages;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using Serilog;

namespace Kitopia.Desktop.Services;

public sealed class NavigationService(IWindowTool? windowTool = null) : INavigationService
{
    private static readonly ILogger Logger = LogManager.Logger.ForContext<NavigationService>();
    private readonly Stack<string> _history = new();

    public string? CurrentPageRoute { get; private set; } = "home";

    public bool CanGoBack => _history.Count > 0;

    public event Action<string>? PageNavigated;

    public NavigationResult Navigate(string route, IReadOnlyDictionary<string, object?>? parameters = null)
    {
        if (string.IsNullOrWhiteSpace(route))
        {
            return NavigationResult.Fail("empty_route", "Route cannot be empty.");
        }

        var resolvedRoute = ResolveRoute(route, parameters);
        if (resolvedRoute is null)
        {
            Logger.Warning("Navigation route not found. Route={Route}", route);
            return NavigationResult.Fail("route_not_found", $"Route '{route}' is not registered.");
        }

        if (string.Equals(CurrentPageRoute, resolvedRoute, StringComparison.Ordinal))
        {
            // Category and search changes inside Settings do not change the route.
            if (resolvedRoute.StartsWith("settings/field/", StringComparison.Ordinal))
                ServiceManager.Services?.GetService<SettingPage>()?.LoadAllConfigs(resolvedRoute["settings/field/".Length..]);
            return NavigationResult.Ok();
        }

        if (!string.IsNullOrWhiteSpace(CurrentPageRoute) &&
            !string.Equals(CurrentPageRoute, "onboarding", StringComparison.Ordinal) &&
            !string.Equals(resolvedRoute, "onboarding", StringComparison.Ordinal))
        {
            _history.Push(CurrentPageRoute);
        }

        CurrentPageRoute = resolvedRoute;
        PageNavigated?.Invoke(resolvedRoute);
        return NavigationResult.Ok();
    }

    public NavigationResult Open(string route, IReadOnlyDictionary<string, object?>? parameters = null)
    {
        if (string.Equals(route, "window/main", StringComparison.Ordinal))
        {
            NavigationResult OpenMainWindow()
            {
                if (Avalonia.Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop
                    || desktop.MainWindow is not { } mainWindow)
                {
                    return NavigationResult.Fail("window_unavailable", "Main window is unavailable.");
                }

                return ShowMainWindow(mainWindow);
            }

            return Dispatcher.UIThread.CheckAccess()
                ? OpenMainWindow()
                : Dispatcher.UIThread.Invoke(OpenMainWindow);
        }

        Logger.Warning("Window route not found. Route={Route}", route);
        return NavigationResult.Fail("route_not_found", $"Window route '{route}' is not registered.");
    }

    internal NavigationResult ShowMainWindow(Window mainWindow)
    {
        NavigationResult Show()
        {
            if (mainWindow is Windows.MainWindow desktopMainWindow)
            {
                desktopMainWindow.CancelFirstAutoHide();
            }
            if (string.Equals(CurrentPageRoute, "onboarding", StringComparison.Ordinal))
            {
                var screen = mainWindow.Screens.ScreenFromWindow(mainWindow) ?? mainWindow.Screens.Primary;
                var scale = screen?.Scaling > 0 ? screen.Scaling : 1.0;
                var workArea = screen?.WorkingArea ?? new PixelRect(0, 0, 1280, 720);
                var maxWidth = Math.Max(320, workArea.Width / scale);
                var maxHeight = Math.Max(240, workArea.Height / scale);
                var preferredMinWidth = Math.Min(mainWindow.MinWidth > 0 ? mainWindow.MinWidth : 480, maxWidth);
                var preferredMinHeight = Math.Min(mainWindow.MinHeight > 0 ? mainWindow.MinHeight : 460, maxHeight);
                var width = Math.Clamp(Math.Min(960, maxWidth - 48), preferredMinWidth, maxWidth);
                var height = Math.Clamp(Math.Min(680, maxHeight - 48), preferredMinHeight, maxHeight);
                mainWindow.Width = width;
                mainWindow.Height = height;
                mainWindow.Position = new PixelPoint(
                    workArea.X + Math.Max(0, (int)((workArea.Width - width * scale) / 2)),
                    workArea.Y + Math.Max(0, (int)((workArea.Height - height * scale) / 2)));
            }
            mainWindow.Show();
            mainWindow.WindowState = WindowState.Normal;
            mainWindow.Activate();
            if (mainWindow.TryGetPlatformHandle() is { } handle)
            {
                (windowTool ?? ServiceManager.Services?.GetService<IWindowTool>())?.SetForegroundWindow(handle.Handle);
            }
            return NavigationResult.Ok();
        }

        return Dispatcher.UIThread.CheckAccess()
            ? Show()
            : Dispatcher.UIThread.Invoke(Show);
    }

    public NavigationResult GoBack()
    {
        if (_history.Count == 0)
        {
            return NavigationResult.Fail("history_empty", "No page in history.");
        }

        CurrentPageRoute = _history.Pop();
        PageNavigated?.Invoke(CurrentPageRoute);
        return NavigationResult.Ok();
    }

    private string? ResolveRoute(string route, IReadOnlyDictionary<string, object?>? parameters)
    {
        if (string.Equals(route, "plugin/settings/select", StringComparison.Ordinal))
        {
            if (parameters is null || !parameters.TryGetValue("pluginInfo", out var value) || value is not string pluginInfo || string.IsNullOrWhiteSpace(pluginInfo))
            {
                return null;
            }

            return $"plugin/settings/select/{pluginInfo}";
        }

        if (string.Equals(route, "plugin/settings/detail", StringComparison.Ordinal))
        {
            if (parameters is null || !parameters.TryGetValue("configKey", out var value) || value is not string configKey || string.IsNullOrWhiteSpace(configKey))
            {
                return null;
            }

            return $"plugin/settings/detail/{configKey}";
        }

        if (route.StartsWith("plugin/settings/select/", StringComparison.Ordinal) ||
            route.StartsWith("plugin/settings/detail/", StringComparison.Ordinal))
        {
            return route;
        }

        if (route.StartsWith("settings/field/", StringComparison.Ordinal)
            && route.Length > "settings/field/".Length)
        {
            return route;
        }

        return route switch
        {
            "home" or "onboarding" or "market" or "plugin" or "scenario" or "hotkey" or "onnx/model-manager" or "downloads" or "index/status" or "device/chat" or "settings" => route,
            _ => null
        };
    }
}
