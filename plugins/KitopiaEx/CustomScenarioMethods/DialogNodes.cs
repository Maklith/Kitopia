using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using PluginCore.CustomScenario.Attribute.Scenario;
using PluginCore.Localization;

namespace KitopiaEx.CustomScenarioMethods;

[ScenarioMethodCategory("lang.kitopiaex.utility.interaction")]
public sealed class DialogNodes
{
    private const string MessageLabel = "message=lang.kitopiaex.dialog.message_text";
    private const string Title = "title=lang.kitopiaex.utility.title";
    private const string TimeoutLabel = "timeout=lang.kitopiaex.dialog.timeout";
    private const string Cancellation = "ct=lang.kitopiaex.utility.cancellation";
    private const string Confirmed = "Confirmed=lang.kitopiaex.dialog.confirmed";
    private const string TimedOut = "TimedOut=lang.kitopiaex.dialog.timed_out";
    private const string Options = "options=lang.kitopiaex.dialog.options";

    [AutoUnbox]
    public sealed record DialogResult([property: AutoUnboxProperty] bool Confirmed, [property: AutoUnboxProperty] bool TimedOut);

    [AutoUnbox]
    public sealed record TextResult([property: AutoUnboxProperty] bool Confirmed, [property: AutoUnboxProperty] bool TimedOut,
        [property: AutoUnboxProperty] string Text);

    [AutoUnbox]
    public sealed record NumberResult([property: AutoUnboxProperty] bool Confirmed, [property: AutoUnboxProperty] bool TimedOut,
        [property: AutoUnboxProperty] double Value);

    [AutoUnbox]
    public sealed record ChoiceResult([property: AutoUnboxProperty] bool Confirmed, [property: AutoUnboxProperty] bool TimedOut,
        [property: AutoUnboxProperty] string Option, [property: AutoUnboxProperty] int Index);

    [AutoUnbox]
    public sealed record MultipleChoiceResult([property: AutoUnboxProperty] bool Confirmed, [property: AutoUnboxProperty] bool TimedOut,
        [property: AutoUnboxProperty] IReadOnlyList<string> Selected);

    [AutoUnbox]
    public sealed record PasswordResult([property: AutoUnboxProperty] bool Confirmed, [property: AutoUnboxProperty] bool TimedOut,
        [property: AutoUnboxProperty, System.ComponentModel.PasswordPropertyText(true)] string Password)
    {
        public override string ToString() => $"PasswordResult {{ Confirmed = {Confirmed}, TimedOut = {TimedOut} }}";
    }

    [ScenarioMethod("lang.kitopiaex.dialog.message", MessageLabel, Title, TimeoutLabel, Cancellation, Confirmed, TimedOut,
        Id = "interaction.message")]
    public Task<DialogResult> Message([SelfInput] string message = "", [SelfInput] string title = "Kitopia",
        [SelfInput] int timeout = 0, CancellationToken ct = default) =>
        OnUi(timeout, ct, () => ShowAsync(title, message, timeout, ct, cancelText: null));

    [ScenarioMethod("lang.kitopiaex.dialog.confirm", MessageLabel, Title, "confirmText=lang.kitopiaex.dialog.confirm_text",
        "cancelText=lang.kitopiaex.dialog.cancel_text", TimeoutLabel, Cancellation, Confirmed, TimedOut, Id = "interaction.confirm")]
    public Task<DialogResult> Confirm([SelfInput] string message = "", [SelfInput] string title = "Kitopia",
        [SelfInput] string confirmText = "", [SelfInput] string cancelText = "", [SelfInput] int timeout = 0,
        CancellationToken ct = default) => OnUi(timeout, ct, () =>
        ShowAsync(title, message, timeout, ct, confirm: ConfirmButton(confirmText), cancelText: cancelText));

    [ScenarioMethod("lang.kitopiaex.dialog.input_text", MessageLabel, Title, "initial=lang.kitopiaex.utility.initial",
        TimeoutLabel, Cancellation, Confirmed, TimedOut, "Text=lang.kitopiaex.text", Id = "interaction.input-text")]
    public Task<TextResult> InputText([SelfInput] string message = "", [SelfInput] string title = "Kitopia",
        [SelfInput] string initial = "", [SelfInput] int timeout = 0, CancellationToken ct = default) =>
        ShowTextAsync(title, message, initial, timeout, ct);

    internal static Task<TextResult> ShowTextAsync(string title, string message, string initial, int timeout, CancellationToken ct) =>
        OnUi(timeout, ct, async () =>
        {
            var input = new TextBox { Text = initial };
            var result = await ShowAsync(title, message, timeout, ct, input);
            return new TextResult(result.Confirmed, result.TimedOut, result.Confirmed ? input.Text ?? "" : "");
        });

    [ScenarioMethod("lang.kitopiaex.dialog.input_number", MessageLabel, Title, "initial=lang.kitopiaex.dialog.initial_number",
        "minimum=lang.kitopiaex.utility.minimum", "maximum=lang.kitopiaex.utility.maximum", TimeoutLabel, Cancellation,
        Confirmed, TimedOut, "Value=lang.kitopiaex.utility.value", Id = "interaction.input-number")]
    public Task<NumberResult> InputNumber([SelfInput] string message = "", [SelfInput] string title = "Kitopia",
        [SelfInput] double initial = 0, [SelfInput] double minimum = int.MinValue, [SelfInput] double maximum = int.MaxValue,
        [SelfInput] int timeout = 0, CancellationToken ct = default) => OnUi(timeout, ct, async () =>
    {
        if (!double.IsFinite(minimum) || !double.IsFinite(maximum) || minimum > maximum)
            throw new ArgumentException(Lang.Get("lang.kitopiaex.dialog.invalid_bounds"));
        if (!double.IsFinite(initial)) throw new ArgumentOutOfRangeException(nameof(initial));
        var value = Math.Clamp(initial, minimum, maximum);
        var input = new TextBox { Text = value.ToString(CultureInfo.CurrentCulture) };
        var confirm = ConfirmButton();
        input.TextChanging += (_, _) => confirm.IsEnabled =
            double.TryParse(input.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out value) &&
            double.IsFinite(value) && value >= minimum && value <= maximum;
        var range = Lang.Format("lang.kitopiaex.dialog.range", minimum, maximum);
        var result = await ShowAsync(title, string.IsNullOrEmpty(message) ? range : message + "\n" + range,
            timeout, ct, input, confirm);
        return new NumberResult(result.Confirmed, result.TimedOut, result.Confirmed ? value : 0);
    });

    [ScenarioMethod("lang.kitopiaex.dialog.select_one", Options, MessageLabel, Title, "defaultIndex=lang.kitopiaex.dialog.default_index",
        TimeoutLabel, Cancellation, Confirmed, TimedOut, "Option=lang.kitopiaex.dialog.option", "Index=lang.kitopiaex.utility.index",
        Id = "interaction.select-one")]
    public Task<ChoiceResult> SelectOne(IReadOnlyList<string> options, [SelfInput] string message = "",
        [SelfInput] string title = "Kitopia", [SelfInput] int defaultIndex = 0, [SelfInput] int timeout = 0,
        CancellationToken ct = default) => OnUi(timeout, ct, async () =>
    {
        ArgumentOutOfRangeException.ThrowIfNegative(defaultIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(defaultIndex, options.Count);
        var input = new ListBox { ItemsSource = options, MaxHeight = 240, SelectedIndex = defaultIndex };
        var confirm = ConfirmButton();
        input.SelectionChanged += (_, _) => confirm.IsEnabled = input.SelectedIndex >= 0;
        var result = await ShowAsync(title, message, timeout, ct, input, confirm);
        var index = result.Confirmed ? input.SelectedIndex : -1;
        return new ChoiceResult(result.Confirmed, result.TimedOut, index >= 0 ? options[index] : "", index);
    });

    [ScenarioMethod("lang.kitopiaex.dialog.select_many", Options, MessageLabel, Title, TimeoutLabel, Cancellation,
        Confirmed, TimedOut, "Selected=lang.kitopiaex.dialog.selected", Id = "interaction.select-many")]
    public Task<MultipleChoiceResult> SelectMany(IReadOnlyList<string> options, [SelfInput] string message = "",
        [SelfInput] string title = "Kitopia", [SelfInput] int timeout = 0, CancellationToken ct = default) =>
        OnUi(timeout, ct, async () =>
        {
            var input = new ListBox
            {
                ItemsSource = options, MaxHeight = 240, SelectionMode = SelectionMode.Multiple | SelectionMode.Toggle
            };
            var result = await ShowAsync(title, message, timeout, ct, input);
            return new MultipleChoiceResult(result.Confirmed, result.TimedOut, result.Confirmed
                ? input.Selection.SelectedIndexes.Order().Select(index => options[index]).ToArray() : []);
        });

    [ScenarioMethod("lang.kitopiaex.dialog.password", MessageLabel, Title, TimeoutLabel, Cancellation, Confirmed, TimedOut,
        "Password=lang.kitopiaex.dialog.password_value", Id = "interaction.password")]
    public Task<PasswordResult> Password([SelfInput] string message = "", [SelfInput] string title = "Kitopia",
        [SelfInput] int timeout = 0, CancellationToken ct = default) => OnUi(timeout, ct, async () =>
    {
        var input = new TextBox { PasswordChar = (char)0x25CF, IsUndoEnabled = false };
        try
        {
            var result = await ShowAsync(title, message, timeout, ct, input);
            return new PasswordResult(result.Confirmed, result.TimedOut, result.Confirmed ? input.Text ?? "" : "");
        }
        finally
        {
            input.Text = null;
        }
    });

    private static async Task<T> OnUi<T>(int timeout, CancellationToken ct, Func<Task<T>> show)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegative(timeout);
        return await Dispatcher.UIThread.InvokeAsync(show).ConfigureAwait(false);
    }

    private static Button ConfirmButton(string? text = null) => new()
    {
        Content = string.IsNullOrWhiteSpace(text) ? Lang.Get("lang.kitopiaex.utility.confirm") : text,
        IsDefault = true, MaxWidth = 180
    };

    private static async Task<DialogResult> ShowAsync(string title, string message, int timeout, CancellationToken ct,
        Control? input = null, Button? confirm = null, string? cancelText = "")
    {
        ct.ThrowIfCancellationRequested();
        var content = new StackPanel { Margin = new Thickness(16), Spacing = 12 };
        if (!string.IsNullOrEmpty(message))
            content.Children.Add(new ScrollViewer
            {
                MaxHeight = 180, Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap }
            });
        if (input is not null) content.Children.Add(input);
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8
        };
        content.Children.Add(buttons);
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (cancelText is not null)
        {
            var cancel = new Button
            {
                Content = string.IsNullOrWhiteSpace(cancelText) ? Lang.Get("lang.kitopiaex.utility.cancel") : cancelText,
                IsCancel = true, MaxWidth = 180
            };
            cancel.Click += (_, _) => completion.TrySetResult(false);
            buttons.Children.Add(cancel);
        }
        confirm ??= ConfirmButton();
        confirm.Click += (_, _) => completion.TrySetResult(true);
        buttons.Children.Add(confirm);
        var window = new Window
        {
            Title = title, Width = 400, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterScreen, Content = content
        };
        window.Closed += (_, _) => completion.TrySetResult(false);
        try
        {
            window.Show();
            (input ?? confirm).Focus();
            if (input is TextBox text) text.SelectAll();
            var wait = timeout == 0 ? Timeout.InfiniteTimeSpan : TimeSpan.FromMilliseconds(timeout);
            return new DialogResult(await completion.Task.WaitAsync(wait, ct), false);
        }
        catch (TimeoutException)
        {
            return new DialogResult(false, true);
        }
        finally
        {
            if (window.IsVisible) window.Close();
            ct.ThrowIfCancellationRequested();
        }
    }
}
