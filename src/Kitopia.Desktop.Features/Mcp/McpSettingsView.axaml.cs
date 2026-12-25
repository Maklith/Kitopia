using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Media;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Feature.Localization;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.Notifications;

namespace Kitopia.Desktop.Features.Mcp;

public sealed partial class McpSettingsView : UserControl
{
    public McpSettingsView() => InitializeComponent();

    public static readonly FuncValueConverter<string, Geometry> AgentIcon = new(name => Geometry.Parse(name switch
    {
        "Pi" => "M2 4 H22 V9 H19 V18 H22 V22 H15 V9 H10 V18 H8 V22 H2 V18 H5 V9 H2 Z",
        "Codex" => "M6 21 C-1 21 -2 11 3 9 C4 3 10 0 15 4 C21 3 25 9 23 14 C24 18 20 21 17 21 Z M6 18 H18 C20 18 21 16 20 14 C23 10 19 5 15 7 C11 3 6 6 6 11 C2 11 2 18 6 18 Z M8 9 L12 12.5 L8 16 L6.5 14.5 L9 12.5 L6.5 10.5 Z M12 14 H17 V16 H12 Z",
        "Claude Code" => "M11 0 H13 L13 8 L17 1 L19 2 L15 9 L22 5 L23 7 L16 11 L24 11 V13 L16 13 L23 17 L22 19 L15 15 L19 22 L17 23 L13 16 L13 24 H11 L11 16 L7 23 L5 22 L9 15 L2 19 L1 17 L8 13 H0 V11 H8 L1 7 L2 5 L9 9 L5 2 L7 1 L11 8 Z",
        "OpenCode" => "M2 1 H22 V23 H2 Z M6 5 V19 H18 V5 Z M7 11 H17 V18 H7 Z",
        "Cursor" => "M12 0 L23 6 L12 12 L1 6 Z M1 7.5 L11 13 V24 L1 18 Z M13 13 L23 7.5 V18 L13 24 L19 15 Z",
        "Gemini CLI" => "M12 0 C13 7 17 11 24 12 C17 13 13 17 12 24 C11 17 7 13 0 12 C7 11 11 7 12 0 Z",
        _ => "M0 0 H24 V24 H0 Z"
    }));

    protected override void OnUnloaded(RoutedEventArgs e)
    {
        (DataContext as McpSettingsViewModel)?.CommitPort();
        base.OnUnloaded(e);
    }

    private async void RotateClicked(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not McpSettingsViewModel { IsBusy: false } model ||
            TopLevel.GetTopLevel(this) is not Window owner ||
            ServiceManager.Services?.GetService<IPromptService>() is not { } prompt) return;

        var regenerate = Lang.Get("lang.kitopia.mcp.regenerate");
        if (await prompt.ConfirmAsync(owner, new ConfirmationRequest
            {
                Title = regenerate,
                Body = Lang.Get("lang.kitopia.mcp.rotate_warning"),
                ConfirmLabel = regenerate,
                CancelLabel = Lang.Get("lang.kitopia.cancel")
            }) && IsLoaded && ReferenceEquals(model, DataContext))
            await model.RegenerateCommand.ExecuteAsync(null);
    }

    private async void CopyClicked(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not McpSettingsViewModel model) return;
        try
        {
            var text = ReferenceEquals(sender, CopyToken) ? McpAccess.Token : model.Endpoint;
            if (string.IsNullOrEmpty(text))
            {
                model.ManualFeedbackKey = "lang.kitopia.mcp.token_error";
                return;
            }
            if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard)
            {
                model.ManualFeedbackKey = "lang.kitopia.mcp.copy_failed";
                return;
            }
            await clipboard.SetTextAsync(text);
            model.ManualFeedbackKey = "lang.kitopia.copied_to_clipboard_notice";
        }
        catch (Exception)
        {
            model.ManualFeedbackKey = "lang.kitopia.mcp.copy_failed";
        }
    }
}
