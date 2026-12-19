using System.ComponentModel;
using System.Drawing;
using Kitopia.Desktop.Features.Utils;
using PluginCore;
using PluginCore.CustomScenario;

namespace Kitopia.Desktop.Features.CustomScenario;

// Run-scoped metadata must not reserve a user key or change the entry schema.
internal sealed class ScenarioRunInputs : ObservableDictionary<string, CustomScenarioValue>
{
    internal const string ResultCallbackKey = "\0scenarioResult";
    internal Action<string>? ReturnResult { get; set; }
    internal string ScenarioId { get; set; } = "";
    internal string TriggerKind { get; init; } = "";
    internal DateTimeOffset? TriggerTime { get; init; }
    internal string? Path { get; init; }
    internal WatcherChangeTypes? Change { get; init; }
    internal string? ProcessName { get; init; }
    internal int Pid { get; init; }
    internal string? Executable { get; init; }
    internal DateTimeOffset? ScheduledTime { get; init; }
    internal nint Window { get; init; }
    internal Point Mouse { get; init; }

    internal static ScenarioRunInputs FromHotKey(IDesktopControl? desktop)
    {
        var now = DateTimeOffset.Now;
        nint window = 0;
        Point mouse = default;
        if (desktop != null)
        {
            // Desktop state is optional. Keep the window even if reading the pointer fails.
            try { window = desktop.GetForegroundWindow(); }
            catch (Exception e) when (e is Win32Exception or NotSupportedException or InvalidOperationException or UnauthorizedAccessException) { }
            try { mouse = desktop.GetMousePosition(); }
            catch (Exception e) when (e is Win32Exception or NotSupportedException or InvalidOperationException or UnauthorizedAccessException) { }
        }
        return new ScenarioRunInputs { TriggerKind = "hotkey", TriggerTime = now, Window = window, Mouse = mouse };
    }
}
