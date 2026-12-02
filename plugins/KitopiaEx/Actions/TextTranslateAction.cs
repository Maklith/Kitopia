using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using KitopiaEx.Translate;
using PluginCore;

namespace KitopiaEx.Actions;

public sealed class TextTranslateAction : IAction
{
    public ActionDefinition Definition { get; } = new()
    {
        Id = "kitopiaex/translate-text", Name = "lang.kitopiaex.translate_text",
        Description = "lang.kitopiaex.translate_text", Category = "lang.kitopia.screenshots_and_images",
        IconSymbol = 0xf834, Order = 120, Surfaces = ActionInputs.CommonSurfaces,
        Inputs = [new("text", ActionInputType.Text, Required: true, RequestIfMissing: true)]
    };

    public ActionAvailability GetAvailability(ActionContext context) => ActionAvailability.Available;

    public IEnumerable<ActionSuggestion> GetSuggestions(ActionContext context)
    {
        var text = context.GetValue<string>("text") ?? context.Query;
        if (text != null && (text.StartsWith(Config.INSTANCE.TranslatePreString, StringComparison.Ordinal) ||
                             text.Length > Config.INSTANCE.TranslateMinCount))
        {
            var translatedText = text.StartsWith(Config.INSTANCE.TranslatePreString, StringComparison.Ordinal)
                ? text[Config.INSTANCE.TranslatePreString.Length..] : text;
            yield return new ActionSuggestion(Definition.Name, ActionInputs.Bind(context, "text", translatedText),
                IconSymbol: Definition.IconSymbol);
            yield break;
        }
        foreach (var suggestion in ActionInputs.Named(Definition, context))
            yield return suggestion;
    }

    public async ValueTask ExecuteAsync(ActionContext context, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var text = context.GetValue<string>("text") ?? context.Query ?? string.Empty;
        var viewModel = new TranslateWindowViewModel { SourceText = text };
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            new TranslateWindow { DataContext = viewModel }.Show();
        });
    }
}
