using System.Reflection;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Features.Services.Plugin;
using Kitopia.Desktop.Features.Utils;
using KitopiaEx.CustomScenarioMethods;
using Microsoft.Extensions.DependencyInjection;
using PluginCore.CustomScenario;
using PluginCore.CustomScenario.Attribute.Scenario;

namespace KitopiaTest.CustomScenario;

[TestClass]
[DoNotParallelize]
public sealed class DialogNodeTests
{
    private readonly DialogNodes _nodes = new();

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<Kitopia.Desktop.App>()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia();

    [TestMethod]
    public void DialogNodes_Metadata_ExposeLocalizedPortsAndDefaultToInfiniteWait()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var ids = new HashSet<string>();
        var keys = new HashSet<string> { typeof(DialogNodes).GetCustomAttribute<ScenarioMethodCategoryAttribute>()!.Name };
        foreach (var method in typeof(DialogNodes).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
        {
            var attribute = method.GetCustomAttribute<ScenarioMethodAttribute>()!;
            Assert.IsTrue(ids.Add(attribute.Id!), method.Name);
            keys.Add(attribute.Name);
            keys.Add(attribute.Name + ".description");
            Assert.AreEqual(typeof(CancellationToken), method.GetParameters()[^1].ParameterType);
            var node = new ScenarioMethod(method, new PluginLocalInfo(), attribute, ScenarioMethodType.PluginMethod, services).GenerateNode();
            foreach (var port in node.Input.Skip(1).Concat(node.Output.Skip(1))) keys.Add(port.Title);
            var timeout = node.Input.Single(port => port.BindingName == "timeout");
            Assert.IsTrue(timeout.InputObject.IsSelf);
            Assert.AreEqual(0, timeout.InputObject.Value);
            var outputs = node.Output.Skip(1).ToDictionary(port => port.AutoUnboxPropertyName, port => port.InputObject.SerializeType);
            Assert.AreEqual(typeof(bool), outputs["Confirmed"]);
            Assert.AreEqual(typeof(bool), outputs["TimedOut"]);
            if (attribute.Id == "interaction.password") Assert.AreEqual(typeof(string), outputs["Password"]);
            if (attribute.Id == "interaction.select-many") Assert.AreEqual(typeof(IReadOnlyList<string>), outputs["Selected"]);
        }
        CollectionAssert.AreEquivalent(new[] { "interaction.message", "interaction.confirm", "interaction.input-text",
            "interaction.input-number", "interaction.select-one", "interaction.select-many", "interaction.password" }, ids.ToArray());
        foreach (var language in new[] { "zh-CN", "en-US" })
        {
            using var stream = typeof(DialogNodes).Assembly.GetManifestResourceStream($"KitopiaEx.lang.{language}.json")!;
            using var resources = JsonDocument.Parse(stream);
            foreach (var key in keys)
                Assert.IsTrue(resources.RootElement.TryGetProperty(key, out var label) && !string.IsNullOrWhiteSpace(label.GetString()), key);
        }
    }

    [TestMethod]
    public async Task InputText_ScenarioTimeout_ClosesWindowAndUnboxesEmptyResult()
    {
        using var services = new ServiceCollection().AddSingleton<DialogNodes>().BuildServiceProvider();
        var method = typeof(DialogNodes).GetMethod(nameof(DialogNodes.InputText))!;
        var node = new ScenarioMethod(method, new PluginLocalInfo(), method.GetCustomAttribute<ScenarioMethodAttribute>()!,
            ScenarioMethodType.PluginMethod, services).GenerateNode();
        node.Input.Single(port => port.BindingName == "timeout").InputObject.Value = 250;
        node.Input.Single(port => port.BindingName == "initial").InputObject.Value = "discard me";
        var values = new ObservableDictionary<string, CustomScenarioValue>();
        var invoked = await RunDialogAsync(() => node.InvokeAsync(CancellationToken.None, [], values, values, values).AsTask(),
            window => Assert.AreEqual("discard me", window.GetVisualDescendants().OfType<TextBox>().Single().Text));
        Assert.IsTrue(invoked);
        var outputs = node.Output.Skip(1).ToDictionary(port => port.AutoUnboxPropertyName, port => port.InputObject.Value);
        Assert.AreEqual(false, outputs["Confirmed"]);
        Assert.AreEqual(true, outputs["TimedOut"]);
        Assert.AreEqual("", outputs["Text"]);
    }

    [TestMethod]
    public async Task Confirm_CustomButtons_UserCancellationIsNotTimeout()
    {
        var result = await RunDialogAsync(() => _nodes.Confirm("Proceed?", confirmText: "Proceed", cancelText: "Go back"), window =>
        {
            var buttons = window.GetVisualDescendants().OfType<Button>().ToArray();
            Assert.AreEqual("Proceed", buttons.Single(button => button.IsDefault).Content);
            var cancel = buttons.Single(button => button.IsCancel);
            Assert.AreEqual("Go back", cancel.Content);
            cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        });
        Assert.AreEqual(new DialogNodes.DialogResult(false, false), result);
    }

    [TestMethod]
    public async Task Message_RunStopped_ClosesWindowAndPropagatesCancellation()
    {
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAsync<OperationCanceledException>(() => RunDialogAsync(() => _nodes.Message(ct: stop.Token),
            _ => stop.Cancel()));
        await Assert.ThrowsAsync<OperationCanceledException>(() => _nodes.Password(ct: stop.Token));
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() => _nodes.Message(timeout: -1));
    }

    [TestMethod]
    public async Task InputNumber_InvalidValuesDisableConfirmationAndBoundsAreInclusive()
    {
        var result = await RunDialogAsync(() => _nodes.InputNumber(initial: 20, minimum: 1, maximum: 10), window =>
        {
            var input = window.GetVisualDescendants().OfType<TextBox>().Single();
            var confirm = window.GetVisualDescendants().OfType<Button>().Single(button => button.IsDefault);
            Assert.AreEqual("10", input.Text);
            foreach (var invalid in new[] { "0", "11", "NaN", "1e999", "" })
            {
                input.Text = invalid;
                Assert.IsFalse(confirm.IsEnabled, invalid);
            }
            input.Text = "1";
            Assert.IsTrue(confirm.IsEnabled);
            confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        });
        Assert.AreEqual(new DialogNodes.NumberResult(true, false, 1), result);
    }

    [TestMethod]
    public async Task SelectOne_DuplicateOptions_PreservesDefaultIndexAndClearsItOnClose()
    {
        var selected = await RunDialogAsync(() => _nodes.SelectOne(["same", "same"], defaultIndex: 1), Confirm);
        Assert.AreEqual(new DialogNodes.ChoiceResult(true, false, "same", 1), selected);
        var closed = await RunDialogAsync(() => _nodes.SelectOne(["first"]), window => window.Close());
        Assert.AreEqual(new DialogNodes.ChoiceResult(false, false, "", -1), closed);
    }

    [TestMethod]
    public async Task SelectMany_Confirmed_ReturnsOptionsInSourceOrder()
    {
        var result = await RunDialogAsync(() => _nodes.SelectMany(["A", "B", "C"]), window =>
        {
            var list = window.GetVisualDescendants().OfType<ListBox>().Single();
            list.Selection.Select(2);
            list.Selection.Select(0);
            Confirm(window);
        });
        Assert.IsTrue(result.Confirmed);
        CollectionAssert.AreEqual(new[] { "A", "C" }, result.Selected.ToArray());
    }

    [TestMethod]
    public async Task Password_Confirmed_MasksInputAndReturnsString()
    {
        using var services = new ServiceCollection().AddSingleton<DialogNodes>().BuildServiceProvider();
        var method = typeof(DialogNodes).GetMethod(nameof(DialogNodes.Password))!;
        var node = new ScenarioMethod(method, new PluginLocalInfo(), method.GetCustomAttribute<ScenarioMethodAttribute>()!,
            ScenarioMethodType.PluginMethod, services).GenerateNode();
        var output = node.Output.Single(port => port.AutoUnboxPropertyName == "Password");
        var target = new ConnectorItem { Source = node, InputObject = new CustomScenarioValue { SerializeType = typeof(string) } };
        var values = new ObservableDictionary<string, CustomScenarioValue>();
        var invoked = await RunDialogAsync(() => node.InvokeAsync(CancellationToken.None,
            [new ConnectionItem { Source = output, Target = target }], values, values, values).AsTask(), window =>
        {
            var input = window.GetVisualDescendants().OfType<TextBox>().Single();
            Assert.AreNotEqual(default(char), input.PasswordChar);
            input.Text = "typed value";
            Confirm(window);
        });
        Assert.IsTrue(invoked);
        Assert.AreEqual(true, node.Output.Single(port => port.AutoUnboxPropertyName == "Confirmed").RuntimeValue);
        Assert.AreEqual("typed value", target.RuntimeValue);
        Assert.IsNull(output.Preview);
        Assert.IsNull(target.Preview);
    }

    [TestMethod]
    public async Task Prompt_LegacyContract_ReturnsTextOrCancelsOnClose()
    {
        var legacy = new InteractionNodes();
        Assert.AreEqual("interaction.prompt", typeof(InteractionNodes).GetMethod(nameof(InteractionNodes.Prompt))!
            .GetCustomAttribute<ScenarioMethodAttribute>()!.Id);
        Assert.AreEqual("original", await RunDialogAsync(() => legacy.Prompt(initial: "original"), Confirm));
        await Assert.ThrowsAsync<OperationCanceledException>(() => RunDialogAsync(() => legacy.Prompt(), window => window.Close()));
    }

    private static void Confirm(Window window) => window.GetVisualDescendants().OfType<Button>()
        .Single(button => button.IsDefault).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static async Task<T> RunDialogAsync<T>(Func<Task<T>> show, Action<Window> interact)
    {
        await using var session = HeadlessUnitTestSession.StartNew(typeof(DialogNodeTests));
        return await session.Dispatch(async () =>
        {
            var opened = new TaskCompletionSource<Window>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = Window.WindowOpenedEvent.AddClassHandler<Window>((window, _) => opened.TrySetResult(window));
            var task = show();
            var window = await opened.Task.WaitAsync(TimeSpan.FromSeconds(5));
            try
            {
                Assert.IsTrue(window.IsVisible);
                interact(window);
                return await task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                if (window.IsVisible)
                {
                    window.Close();
                    Assert.Fail("The dialog did not close before its task completed.");
                }
            }
        }, CancellationToken.None);
    }
}
