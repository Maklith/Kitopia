using System.Diagnostics;
using PluginCore;
using PluginCore.SearchWindow.InputData;

namespace Kitopia.Desktop.Features.Search.InputProcessing;

public sealed class KnowCommandAnalyzer : IAction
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

    public IEnumerable<ActionSuggestion> GetSuggestions(ActionContext context)
    {
        var inputs = BuiltInSearchInputs.GetInputs(context);
        foreach (var input in inputs)
        {
            if (input.InputType != InputType.命令 || input.Data is not string command)
                continue;

            var values = BuiltInSearchInputs.Bind(context);
            values["command"] = command;
            yield return new ActionSuggestion(
                "执行命令:" + command,
                values,
                null,
                Icon,
                false,
                command);
            yield break;
        }
    }

    public ValueTask ExecuteAsync(ActionContext context, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var command = context.GetValue<string>("command") ??
                      BuiltInSearchInputs.GetInputs(context)
                          .FirstOrDefault(input => input.InputType == InputType.命令)?.Data as string;
        if (string.IsNullOrWhiteSpace(command))
            throw new ArgumentException("命令动作缺少命令输入。", nameof(context));

        Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c {command} & pause",
            UseShellExecute = false,
            CreateNoWindow = false
        });
        return ValueTask.CompletedTask;
    }
}
