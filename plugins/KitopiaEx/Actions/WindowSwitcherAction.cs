using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using PluginCore.Localization;
using PluginCore;

namespace KitopiaEx.Actions;

public sealed class WindowSwitcherAction : IAction
{
    public ActionDefinition Definition { get; } = new()
    {
        Id = "kitopiaex/window-switcher", Name = "lang.kitopiaex.window_switcher",
        Description = "lang.kitopiaex.window_switcher.description", Category = "lang.kitopia.search_and_windows",
        IconSymbol = 0xf60a, Order = 50, Surfaces = ActionInputs.CommonSurfaces | ActionSurface.Scenario,
        Inputs = [new("sourceWindow", ActionInputType.Window, Required: true, RequestIfMissing: true)]
    };

    public ActionAvailability GetAvailability(ActionContext context) =>
        context.Origin != ActionOrigin.Scenario || context.GetValue("sourceWindow") is nint handle && handle != 0
            ? ActionAvailability.Available
            : ActionAvailability.Unavailable(Lang.Get("lang.kitopiaex.window_required"));

    public IEnumerable<ActionSuggestion> GetSuggestions(ActionContext context)
    {
        if (string.IsNullOrWhiteSpace(context.Query) ||
            Kitopia.ServiceProvider.GetService(typeof(IWindowTool)) is not IWindowTool windowTool)
            yield break;
        foreach (var window in windowTool.GetAllWindows())
        {
            if (string.IsNullOrWhiteSpace(window.Title) || !context.MatchesQuery(window.Title))
                continue;
            yield return new ActionSuggestion(window.Title,
                ActionInputs.Bind(context, "sourceWindow", window.Hwnd),
                Description: window.ModuleFileName, IconSymbol: 0, ShowAsMiniApp: false,
                OnlyKey: $"{Definition.Id}/{window.Hwnd}", FileType: FileType.窗口,
                GetIconAction: _ => windowTool.GetWindowIcon(window.Hwnd));
        }
    }

    public ValueTask ExecuteAsync(ActionContext context, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var handle = context.GetValue("sourceWindow") is nint windowHandle ? windowHandle : nint.Zero;
        if (handle == nint.Zero) throw new ArgumentException(Lang.Get("lang.kitopiaex.window_required"), nameof(context));
        Kitopia.ServiceProvider.GetRequiredService<IWindowTool>().SetForegroundWindow(handle);
        return ValueTask.CompletedTask;
    }
}
