using System.Collections.Concurrent;
using System.Reflection;
using Kitopia.Feature.Localization;
using Kitopia.Desktop.Features.Ocr;
using Kitopia.Desktop.Features.Search.ViewModels;
using Kitopia.Desktop.Features.Services;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.Utils;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.Onnx;
using PluginCore.SearchWindow.InputData;
using PluginCore.SearchWindow.InputDataAnalyzer;

namespace Kitopia.Desktop.Features.Services.Plugin;

public static class PluginOverall
{
    internal const string BuiltInFeatureSource = "Kitopia";

    public static readonly Dictionary<string, List<ScreenCaptureExMethod>> ScreenCaptureExMethods = new();
    public static readonly Dictionary<string, List<OnnxModelInfoWrapper>> OnnxModelInfos = new();
    public static readonly Dictionary<string, Dictionary<string, Func<IInferenceSession>>> OnnxRuntimes = new();

    public static readonly ConcurrentDictionary<string, List<Func<InputDataAnalyzeTimeFlags, string?, IEnumerable<InputData>>>>
        SearchWindowInputDataIdentifies = new();

    public static readonly ConcurrentDictionary<string, List<(Func<InputDataAnalyzeTimeFlags>,
        Func<IEnumerable<InputData>, IEnumerable<SearchViewItem>>)>> SearchWindowInputDataAnalyzers = new();

    public static List<OnnxModelInfoWrapper> AllOnnxModelInfos =>
        OnnxModelInfos.Values.SelectMany(entries => entries).ToList();

    public static List<string> AllTargetDevices => OnnxRuntimes.Values.SelectMany(entries => entries.Keys).ToList();

    public static IReadOnlyList<IAction> AllScreenCaptureActions =>
        ServiceManager.Services?.GetService<IActionRegistry>()?.GetActions(ActionSurface.ScreenCapture) ?? [];

    public static Func<IInferenceSession>? GetOnnxRuntime(string targetDevice) =>
        OnnxRuntimes.Values.SelectMany(entries => entries)
            .FirstOrDefault(entry => entry.Key == targetDevice).Value;

    static PluginOverall() => OnnxModelInfos.Add(BuiltInFeatureSource, OcrModelPackage.CreateModelInfos().ToList());

    public static void InitializeContextMenu(IActionRegistry? registry = null, IExplorerContextMenuConfiger? configer = null)
    {
        registry ??= ServiceManager.Services?.GetService<IActionRegistry>();
        if (registry is null) return;
        configer ??= ServiceManager.Services?.GetService<IExplorerContextMenuConfiger>();
        registry.ActionsChanged += (_, _) => UpdateContextMenu(registry, configer);
        UpdateContextMenu(registry, configer);
    }

    internal static void UpdateContextMenu(IActionRegistry registry, IExplorerContextMenuConfiger? configer)
    {
        configer ??= ServiceManager.Services?.GetService<IExplorerContextMenuConfiger>();
        if (configer is null) return;
        var executable = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Kitopia.Desktop.exe");
        var items = registry.GetActions(ActionSurface.Explorer).Select(action => new ContextMenuItem
        {
            Title = Lang.Get(action.Definition.Name),
            Icon = action is CustomScenario.CustomScenario scenario
                ? ExplorerMenuSettings.ScenarioIcon(scenario.Uuid) ?? executable : executable,
            Command = executable,
            Arguments = StartupArgumentManager.GenerateActionCmd(action.Definition.Id, "{all}")
        }).ToList();
        if (configer.OverwriteMenuItems(items)) ExplorerMenuSettings.RemoveSupersededScenarioIcons(items);
    }
}
