using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Feature.Localization;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;

namespace Kitopia.Desktop.Features.Mcp;

public static class McpAccess
{
    internal static readonly IReadOnlyDictionary<string, string> Operations = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["list"] = "lang.kitopia.mcp.list",
        ["read"] = "lang.kitopia.mcp.read",
        ["draft"] = "lang.kitopia.mcp.draft",
        ["edit"] = "lang.kitopia.mcp.edit",
        ["save"] = "lang.kitopia.mcp.save",
        ["overwrite"] = "lang.kitopia.mcp.overwrite",
        ["run"] = "lang.kitopia.mcp.run",
        ["triggers"] = "lang.kitopia.mcp.triggers",
        ["delete"] = "lang.kitopia.mcp.delete",
        ["result"] = "lang.kitopia.mcp.result"
    };

    public static bool Enabled => ConfigManger.Config?.mcpEnabled == true && Port is > 0 and <= 65535 && Token.Length > 0;
    public static int Port => ConfigManger.Config?.mcpPort ?? 30513;
    public static string Token
    {
        get
        {
            try { return ConfigManger.Config?.McpToken ?? string.Empty; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return string.Empty; }
        }
    }

    internal static McpPermission PermissionFor(KitopiaConfig config, string operation)
    {
        if (config.mcpPermissions is null || !Operations.ContainsKey(operation)) return McpPermission.Deny;
        if (config.mcpPermissions.TryGetValue(operation, out var value))
            return Enum.IsDefined(value) ? value : McpPermission.Deny;
        return operation == "draft" ? McpPermission.Allow : McpPermission.Ask;
    }

    public static async Task<bool> ConfirmAsync(string operation, string detail, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested || string.IsNullOrEmpty(operation) || !Enabled) return false;
        var config = ConfigManger.Config;
        switch (PermissionFor(config, operation))
        {
            case McpPermission.Allow: return true;
            case McpPermission.Ask: break;
            default: return false;
        }

        if (!Dispatcher.UIThread.CheckAccess() ||
            Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime { MainWindow: { } owner } ||
            owner.OwnedWindows.Any(window => window.IsVisible)) return false;

        try
        {
            if ((!owner.IsVisible || owner.WindowState == WindowState.Minimized) &&
                ServiceManager.Services?.GetService<INavigationService>()?.Open("window/main").Success != true)
                return false;
            if (!owner.IsVisible || owner.WindowState == WindowState.Minimized) return false;

            var token = Token;
            var deny = new Button { Content = Lang.Get("lang.kitopia.mcp.deny"), IsCancel = true };
            var allow = new Button { Content = Lang.Get("lang.kitopia.mcp.allow_once") };
            var prompt = new Window
            {
                Title = Lang.Get("lang.kitopia.mcp.request"),
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Width = 480,
                SizeToContent = SizeToContent.Height,
                CanResize = false,
                Content = new StackPanel
                {
                    Margin = new Thickness(20), Spacing = 14,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = Lang.Format("lang.kitopia.mcp.confirm", Lang.Get(Operations[operation])),
                            FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap
                        },
                        new ScrollViewer
                        {
                            MaxHeight = 240,
                            Content = new TextBlock
                            {
                                Text = detail.Replace(token, "••••", StringComparison.Ordinal),
                                TextWrapping = TextWrapping.Wrap
                            }
                        },
                        new StackPanel
                        {
                            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                            Spacing = 8, Children = { deny, allow }
                        }
                    }
                }
            };
            deny.Click += (_, _) => prompt.Close(false);
            allow.Click += (_, _) => prompt.Close(true);
            // The desktop closes to the tray instead of closing its main window.
            void OnOwnerChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
            {
                if (args.Property == Visual.IsVisibleProperty && !owner.IsVisible && prompt.IsVisible)
                    prompt.Close(false);
            }
            owner.PropertyChanged += OnOwnerChanged;
            try
            {
                return await prompt.ShowDialog<bool>(owner).WaitAsync(TimeSpan.FromMinutes(2), cancellationToken) &&
                       !cancellationToken.IsCancellationRequested && owner.IsVisible && Enabled && token == Token &&
                       ReferenceEquals(config, ConfigManger.Config) && PermissionFor(config, operation) != McpPermission.Deny;
            }
            finally
            {
                owner.PropertyChanged -= OnOwnerChanged;
                if (prompt.IsVisible) prompt.Close(false);
            }
        }
        catch (Exception)
        {
            // Dismissal, timeout, cancellation or UI failure never grants access.
            return false;
        }
    }
}
