using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Feature.Localization;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.Notifications;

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

            var prompt = ServiceManager.Services?.GetService<IPromptService>();
            var token = Token;
            if (prompt is null || token.Length == 0) return false;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(2));
            var question = Lang.Format("lang.kitopia.mcp.confirm", Lang.Get(Operations[operation]));
            var confirmed = await prompt.ConfirmAsync(owner, new ConfirmationRequest
            {
                Title = Lang.Get("lang.kitopia.mcp.request"),
                Body = question + "\n\n" + detail.Replace(token, "••••", StringComparison.Ordinal),
                ConfirmLabel = Lang.Get("lang.kitopia.mcp.allow_once"),
                CancelLabel = Lang.Get("lang.kitopia.mcp.deny"),
                Severity = PluginCore.Notifications.NotificationSeverity.Warning
            }, timeout.Token);
            return confirmed && !timeout.IsCancellationRequested && owner.IsVisible && Enabled && token == Token &&
                   ReferenceEquals(config, ConfigManger.Config) && PermissionFor(config, operation) != McpPermission.Deny;
        }
        catch (Exception)
        {
            // Dismissal, timeout, cancellation or UI failure never grants access.
            return false;
        }
    }
}
