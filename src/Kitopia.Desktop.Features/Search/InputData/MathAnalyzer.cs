using Kitopia.Feature.Localization;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.Notifications;
using PluginCore.SearchWindow.InputData;
using Math = Kitopia.Desktop.Features.Search.Utilities.Math;

namespace Kitopia.Desktop.Features.Search.InputProcessing;

public sealed class MathAnalyzer : IAction
{
    private const string ActionId = "kitopia/search/math";
    private const int Icon = 61547;

    public ActionDefinition Definition { get; } = new()
    {
        Id = ActionId,
        Name = "lang.kitopia.search.type.math",
        Description = "lang.kitopia.search.type.math_expression",
        Category = "lang.kitopia.search_and_windows",
        IconSymbol = Icon,
        Order = 2,
        Surfaces = ActionSurface.Search
    };

    public IEnumerable<ActionSuggestion> GetSuggestions(ActionContext context)
    {
        var inputs = BuiltInSearchInputs.GetInputs(context);
        foreach (var input in inputs)
        {
            if (input.InputType != InputType.数学表达式 || input.Data is not string inputValue)
                continue;

            var expression = inputValue.Trim('=');
            var displayValue = EvaluateDisplayValue(expression);
            var values = BuiltInSearchInputs.Bind(context);
            var isValid = displayValue.StartsWith('=');
            values["expression"] = expression;
            values["result"] = isValid ? displayValue[1..] : displayValue;
            values["isValid"] = isValid;
            yield return new ActionSuggestion(
                displayValue,
                values,
                null,
                Icon,
                false,
                expression,
                FileType: FileType.数学运算);
        }
    }

    public async ValueTask ExecuteAsync(ActionContext context, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (context.GetValue<bool>("isValid") is false)
            return;

        var result = context.GetValue<string>("result");
        if (result is null)
        {
            var expression = context.GetValue<string>("expression");
            if (expression is null)
                expression = BuiltInSearchInputs.GetInputs(context)
                    .FirstOrDefault(input => input.InputType == InputType.数学表达式)?.Data as string;
            if (string.IsNullOrWhiteSpace(expression))
                throw new ArgumentException("数学动作缺少表达式输入。", nameof(context));
            result = EvaluateResult(expression);
            if (result is null)
                return;
        }

        var services = ServiceManager.RequiredServices;
        services.GetRequiredService<IClipboardService>().SetText(result);
        await services.GetRequiredService<INotificationService>().NotifyAsync(
            "Kitopia",
            Lang.Format("lang.kitopia.messages.calculation_result_value_copied_to_clipboard", result),
            NotificationSeverity.Success);
    }

    private static string EvaluateDisplayValue(string expression)
    {
        try
        {
            return "=" + Math.Evaluate(expression);
        }
        catch (Exception)
        {
            return Lang.Get("lang.kitopia.invalid_expression");
        }
    }

    private static string? EvaluateResult(string expression)
    {
        try
        {
            return Math.Evaluate(expression).ToString();
        }
        catch (Exception)
        {
            return null;
        }
    }
}
