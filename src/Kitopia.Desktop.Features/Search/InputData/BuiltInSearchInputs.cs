using Kitopia.Desktop.Features.Services.Plugin;
using PluginCore;
using PluginCore.SearchWindow.InputData;

namespace Kitopia.Desktop.Features.Search.InputProcessing;

public static class BuiltInSearchInputs
{
    private const string Owner = "Kitopia";

    public static IReadOnlyList<IAction> CreateActions(IServiceProvider? services = null) =>
    [
        new PathAnalyzer(),
        new MathAnalyzer(),
        new KnowCommandAnalyzer(services),
        new UrlAnalyzer(services)
    ];

    internal static IReadOnlyList<InputData> GetInputs(ActionContext context) =>
        context.GetValue<IReadOnlyList<InputData>>("inputs") ?? Array.Empty<InputData>();

    internal static Dictionary<string, object?> Bind(ActionContext context) =>
        new(context.Values)
        {
            ["query"] = context.Query
        };

    public static void EnsureRegistered()
    {
        var pathIdentifier = new PathIdentifier();
        var mathIdentifier = new MathIdentifier();
        var knowCommandIdentifier = new KnowCommandIdentifier();
        var urlIdentifier = new UrlIdentifier();

        PluginOverall.SearchWindowInputDataIdentifies.TryAdd(Owner,
        [
            pathIdentifier.IdentifyInputData,
            mathIdentifier.IdentifyInputData,
            knowCommandIdentifier.IdentifyInputData,
            urlIdentifier.IdentifyInputData
        ]);
    }
}
