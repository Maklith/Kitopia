using Kitopia.Desktop.Abstractions.Shell;
using Kitopia.Desktop.Features.Services;
using Kitopia.Feature.Localization;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.SearchWindow.InputData;

namespace Kitopia.Desktop.Features.Search.InputProcessing;

public sealed class UrlAnalyzer : IAction
{
    private const string ActionId = "kitopia/search/url";
    private const int Icon = 62555;

    public ActionDefinition Definition { get; } = new()
    {
        Id = ActionId,
        Name = "lang.kitopia.search.type.url",
        Description = "lang.kitopia.messages.open_website_value",
        Category = "lang.kitopia.search_and_windows",
        IconSymbol = Icon,
        Order = 4,
        Surfaces = ActionSurface.Search
    };

    public IEnumerable<ActionSuggestion> GetSuggestions(ActionContext context)
    {
        var inputs = BuiltInSearchInputs.GetInputs(context);
        foreach (var input in inputs)
        {
            if (input.InputType != InputType.网址 || input.Data is not string inputUrl)
                continue;

            var url = NormalizeUrl(inputUrl);
            var values = BuiltInSearchInputs.Bind(context);
            values["url"] = url;
            yield return new ActionSuggestion(
                Lang.Format("lang.kitopia.messages.open_website_value", url),
                values,
                null,
                Icon,
                false,
                url);
        }
    }

    public ValueTask ExecuteAsync(ActionContext context, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var url = context.GetValue<string>("url") ??
                  BuiltInSearchInputs.GetInputs(context)
                      .FirstOrDefault(input => input.InputType == InputType.网址)?.Data as string;
        if (string.IsNullOrWhiteSpace(url))
            throw new ArgumentException("网址动作缺少网址输入。", nameof(context));

        ServiceManager.Services.GetRequiredService<IDesktopShell>().Open(NormalizeUrl(url));
        return ValueTask.CompletedTask;
    }

    internal static string NormalizeUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        (uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) ||
         uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
            ? uri.ToString()
            : "https://" + value;
}
