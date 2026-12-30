using Kitopia.Desktop.Abstractions.Shell;
using Kitopia.Feature.Localization;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.SearchWindow.InputData;

namespace Kitopia.Desktop.Features.Search.InputProcessing;

public sealed class KnowCommandAnalyzer(IServiceProvider? services = null) : IAction
{
    private const string ActionId = "kitopia/search/command";
    private const int Icon = 61039;

    public ActionDefinition Definition { get; } = new()
    {
        Id = ActionId,
        Name = "lang.kitopia.search.type.command",
        Description = "lang.kitopia.search.type.command",
        Category = "lang.kitopia.search_and_windows",
        IconSymbol = Icon,
        Order = 3,
        Surfaces = ActionSurface.Search
    };

    private IDesktopShell? Shell => services?.GetService<IDesktopShell>();

    public ActionAvailability GetAvailability(ActionContext context) =>
        Shell?.CanRunCommand == true
            ? ActionAvailability.Available
            : ActionAvailability.Unavailable(Lang.Get("lang.kitopia.this_feature_is_unavailable_on_this_platform"));

    public IEnumerable<ActionSuggestion> GetSuggestions(ActionContext context)
    {
        if (Shell?.CanRunCommand != true)
            yield break;

        var inputs = BuiltInSearchInputs.GetInputs(context);
        foreach (var input in inputs)
        {
            if (input.InputType != InputType.命令 || input.Data is not string rawCommand)
                continue;

            var command = rawCommand.Trim();
            if (string.IsNullOrEmpty(command))
                continue;

            var values = BuiltInSearchInputs.Bind(context);
            values["command"] = command;
            yield return new ActionSuggestion(
                Lang.Format("lang.kitopia.messages.run_command_value", command),
                values,
                null,
                Icon,
                false,
                command,
                FileType: FileType.命令);
            yield break;
        }
    }

    public ValueTask ExecuteAsync(ActionContext context, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var command = (context.GetValue<string>("command") ??
                       BuiltInSearchInputs.GetInputs(context)
                           .FirstOrDefault(input => input.InputType == InputType.命令)?.Data as string)?.Trim();
        if (string.IsNullOrWhiteSpace(command))
            throw new ArgumentException("命令动作缺少命令输入。", nameof(context));

        var shell = Shell;
        if (shell?.CanRunCommand != true)
            throw new InvalidOperationException(Lang.Get("lang.kitopia.this_feature_is_unavailable_on_this_platform"));

        shell.RunCommand(command);
        return ValueTask.CompletedTask;
    }
}
