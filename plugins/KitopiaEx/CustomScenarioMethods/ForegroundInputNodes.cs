using System;
using System.Linq;
using System.Threading;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.CustomScenario.Attribute.Scenario;
using PluginCore.Localization;
using SharpHook;
using SharpHook.Data;

namespace KitopiaEx.CustomScenarioMethods;

[ScenarioMethodCategory("lang.kitopiaex.desktop")]
public sealed class ForegroundInputNodes
{
    [ScenarioMethod("lang.kitopiaex.input.click_at", "x=lang.kitopiaex.window.screen_x", "y=lang.kitopiaex.window.screen_y",
        "button=lang.kitopiaex.utility.mouse_button", "ct=lang.kitopiaex.utility.cancellation", Id = "mouse.click-at")]
    public static void ClickAt([SelfInput] int x = 0, [SelfInput] int y = 0, [SelfInput] int button = 1,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (button is < 1 or > 3) throw new ArgumentOutOfRangeException(nameof(button));
        var mouse = new MouseNodes(Kitopia.ServiceProvider?.GetService<IEventSimulator>());
        mouse.Move(x, y, ct: ct);
        mouse.Click(button, ct);
    }

    [ScenarioMethod("lang.kitopiaex.input.text", "text=lang.kitopiaex.text", "ct=lang.kitopiaex.utility.cancellation",
        Id = "keyboard.type-text")]
    public static void TypeText([SelfInput] string text = "", CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length == 0) return;
        if (text.Any(char.IsControl)) throw new ArgumentException(Lang.Get("lang.kitopiaex.input.plain_text"), nameof(text));
        var simulator = Kitopia.ServiceProvider?.GetService<IEventSimulator>() ?? new EventSimulator();
        if (new DesktopControlNodes().GetForegroundWindow(ct) == 0)
            throw new InvalidOperationException(Lang.Get("lang.kitopiaex.input.no_foreground"));
        var result = simulator.SimulateTextEntry(text);
        if (result != UioHookResult.Success)
            throw new InvalidOperationException(Lang.Format("lang.kitopiaex.input.text_failed", result));
    }
}
