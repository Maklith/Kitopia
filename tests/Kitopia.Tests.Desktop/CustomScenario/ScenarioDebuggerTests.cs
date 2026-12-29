using System.Text.Json;
using System.Threading.Channels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Messaging;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Features.CustomScenario.ViewModels.TaskEditor;
using Kitopia.Desktop.Features.Mcp;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Utils;
using Kitopia.Desktop.Windows.TaskEditors;
using Kitopia.Feature.Localization;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.CustomScenario;

namespace KitopiaTest.CustomScenario;

[TestClass]
[DoNotParallelize]
public sealed class ScenarioDebuggerTests
{
    [TestMethod]
    public async Task RunAsync_BreakpointStopsAfterDependencies_StepExecutesOneNodeAndNormalRunIgnoresBreakpoints()
    {
        using var services = ScenarioPersistenceTests.CreateServices();
        using var graph = ScenarioGraphEditing.Create();
        var start = (ScenarioMethodNode)graph.Nodes[0];
        var source = new ScenarioMethod(ScenarioMethodType.VariableGet)
            { ValueName = "source", ValueDataType = typeof(int) }.GenerateNode();
        var assign = new ScenarioMethod(ScenarioMethodType.VariableSet)
            { ValueName = "result", ValueDataType = typeof(int) }.GenerateNode();
        var next = new ScenarioMethod(ScenarioMethodType.OneToTwo).GenerateNode();
        graph.Values.Add("source", new CustomScenarioValue(typeof(int), 42));
        graph.Values.Add("result", new CustomScenarioValue(typeof(int), 0));
        graph.Nodes.Add(source);
        graph.Nodes.Add(assign);
        graph.Nodes.Add(next);
        graph.Connections.Add(new ConnectionItem { Source = start.Output[0], Target = assign.Input[0] });
        graph.Connections.Add(new ConnectionItem { Source = source.Output[1], Target = assign.Input[1] });
        graph.Connections.Add(new ConnectionItem { Source = assign.Output[0], Target = next.Input[0] });
        source.HasBreakpoint = true;
        assign.HasBreakpoint = true;

        var session = new ScenarioDebugger();
        var stops = Channel.CreateUnbounded<ScenarioNodeBase>();
        session.Paused += node => stops.Writer.TryWrite(node);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var previous = ServiceManager.Services;
        ServiceManager.Services = services;
        try
        {
            var version = ScenarioDraft.Version(graph);
            var run = session.RunAsync(graph, new Dictionary<string, object?>(), timeout.Token);
            Assert.IsNull(graph.Debugger, "The editor's caller must not inherit its debug session.");
            Assert.AreSame(source, await stops.Reader.ReadAsync(timeout.Token));
            var read = session.Watch(false)!.Groups.Single(g => g.Title == Lang.Get("lang.kitopia.editor.debug_read"));
            Assert.AreEqual("source", read.Values.Single().Name);
            Assert.AreEqual("42", read.Values.Single().Preview.Summary);
            session.Resume(ScenarioDebugAction.Continue);
            Assert.AreSame(assign, await stops.Reader.ReadAsync(timeout.Token));
            Assert.AreEqual(NodeStatus.Verified, source.Status);
            Assert.AreEqual(42, assign.Input[1].RuntimeValue);
            Assert.AreNotEqual(NodeStatus.Running, assign.Status);
            Assert.AreEqual(0, graph.Values["result"].Value);
            var before = session.Watch(false);
            Assert.IsNotNull(before);
            Assert.IsNotNull(source.Title);
            var previousTitle = Lang.Format("lang.kitopia.editor.debug_previous", Lang.Get(source.Title));
            var prior = before.Groups.Single(g => g.Title == previousTitle);
            Assert.AreEqual("42", prior.Values.Single().Preview.Summary);
            Assert.AreEqual("42", before.Port(assign.Input[1]).Preview.Summary);
            Assert.AreEqual("42", before.Port(source.Output[1]).Preview.Summary);
            Assert.AreEqual("0", before.Groups.Single(g => g.Title == Lang.Get("lang.kitopia.editor.debug_before_write")).Values[0].Preview.Summary);
            session.Resume(ScenarioDebugAction.InspectResult);
            Assert.AreSame(assign, await stops.Reader.ReadAsync(timeout.Token));
            Assert.IsTrue(session.IsResult);
            var written = session.Watch(false)!.Groups.Single(g => g.Title == Lang.Get("lang.kitopia.editor.debug_written"));
            Assert.AreEqual("0", written.Values[0].Preview.Summary);
            Assert.AreEqual("42", written.Values[1].Preview.Summary);
            Assert.IsTrue(written.Values[1].Changed);
            session.Resume(ScenarioDebugAction.Step);
            Assert.AreSame(next, await stops.Reader.ReadAsync(timeout.Token));
            Assert.IsFalse(session.IsResult);
            var change = session.Watch(false)!.Groups.Single(g => g.Title == Lang.Get("lang.kitopia.editor.debug_changes")).Values.Single();
            Assert.AreEqual("result", change.Name);
            Assert.AreEqual("0 → 42", change.Change);
            Assert.AreEqual(42, graph.RunValues["result"].Value);
            Assert.AreEqual(0, graph.Values["result"].Value);
            session.Resume(ScenarioDebugAction.Continue);
            await run.WaitAsync(timeout.Token);
            Assert.IsFalse(session.IsPaused);

            Assert.AreEqual(version, ScenarioDraft.Version(graph));
            Assert.AreSame(graph.Values, graph.RunValues);
            graph.Values["source"].Value = 57;
            await graph.RunAsync(cancellationToken: timeout.Token);
            Assert.AreEqual(57, assign.Input[1].RuntimeValue);
            Assert.AreEqual(NodeStatus.Verified, assign.Status);
            Assert.AreEqual(0, graph.Values["result"].Value);
            Assert.IsFalse(stops.Reader.TryRead(out _));
        }
        finally
        {
            timeout.Cancel();
            ServiceManager.Services = previous;
        }
    }

    [TestMethod]
    public async Task InspectLastNode_ShowsOnlyThisInvocationResultAndKeepsItPaused()
    {
        using var graph = ScenarioGraphEditing.Create();
        var start = (ScenarioMethodNode)graph.Nodes[0];
        var expression = new ScenarioMethod(ScenarioMethodType.Expression).GenerateNode();
        graph.Nodes.Add(expression);
        graph.Connections.Add(new ConnectionItem { Source = start.Output[0], Target = expression.Input[0] });
        expression.HasBreakpoint = true;
        expression.Input[2].InputObject.Value = 20d;
        expression.Input[3].InputObject.Value = 22d;
        expression.Output[1].InputObject.Value = 789d;
        var session = new ScenarioDebugger();
        var stops = Channel.CreateUnbounded<ScenarioNodeBase>();
        session.Paused += node => stops.Writer.TryWrite(node);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        graph.Debugger = session;
        var run = graph.ExecutePhaseAsync(start, new(), timeout.Token);
        try
        {
            Assert.AreSame(expression, await stops.Reader.ReadAsync(timeout.Token));
            var before = session.Watch(false)!;
            Assert.AreEqual("20", before.Port(expression.Input[2]).Preview.Summary);
            Assert.AreEqual("22", before.Port(expression.Input[3]).Preview.Summary);
            Assert.AreEqual(Lang.Get("lang.kitopia.editor.debug_pending"), before.Port(expression.Output[1]).Preview.Summary);
            Assert.AreEqual("••••", before.Port(expression.Input[1]).Preview.Summary);
            Assert.AreEqual("x + y", session.Watch(true)!.Port(expression.Input[1]).Preview.Summary);
            session.Resume(ScenarioDebugAction.InspectResult);
            Assert.AreSame(expression, await stops.Reader.ReadAsync(timeout.Token));
            Assert.IsTrue(session.IsResult);
            Assert.IsFalse(run.IsCompleted);
            Assert.AreEqual("42", session.Watch(false)!.Port(expression.Output[1]).Preview.Summary);
            session.Resume(ScenarioDebugAction.Continue);
            await run;
            Assert.IsFalse(stops.Reader.TryRead(out _));
            Assert.IsNull(session.Watch(true));
        }
        finally
        {
            timeout.Cancel();
            graph.Debugger = null;
        }
    }

    [TestMethod]
    public async Task PauseAtNodeAsync_PauseWaitsForNextNode_CancellationReleasesWaitAndWatch()
    {
        using var graph = ScenarioGraphEditing.Create();
        using var stop = new CancellationTokenSource();
        var session = new ScenarioDebugger();
        await session.PauseAtNodeAsync(graph.Nodes[0], graph, stop.Token);
        session.Pause();
        var waiting = session.PauseAtNodeAsync(graph.Nodes[1], graph, stop.Token);
        Assert.IsTrue(session.IsPaused);
        Assert.IsFalse(waiting.IsCompleted);
        stop.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.IsFalse(session.IsPaused);
        Assert.IsNull(session.Watch(showText: true));
    }

    [TestMethod]
    public async Task WaitUntil_TimeoutClearsConditionBreakpointBeforeTimeoutBranch()
    {
        var editor = new TaskEditorViewModel();
        using var graph = editor.Scenario;
        var condition = new ScenarioMethod(ScenarioMethodType.IsZero).GenerateNode();
        var wait = new ScenarioMethod(ScenarioMethodType.WaitUntil).GenerateNode();
        var done = new ScenarioMethod(ScenarioMethodType.Stop).GenerateNode();
        wait.Input[2].InputObject.Value = 250;
        condition.HasBreakpoint = true;
        graph.Nodes.Add(condition);
        graph.Nodes.Add(wait);
        graph.Nodes.Add(done);
        var start = (ScenarioMethodNode)graph.Nodes[0];
        graph.Connections.Add(new ConnectionItem { Source = start.Output[0], Target = wait.Input[0] });
        graph.Connections.Add(new ConnectionItem { Source = condition.Output[1], Target = wait.Input[1] });
        graph.Connections.Add(new ConnectionItem { Source = wait.Output[1], Target = done.Input[0] });
        var cleared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var session = new ScenarioDebugger(async () =>
        {
            Assert.AreSame(condition, editor.DebugNode);
            editor.DebugNode = null;
            cleared.SetResult();
            await release.Task.WaitAsync(timeout.Token);
        });
        session.Paused += node => { editor.DebugNode = node; editor.ShowDebugText = true; };
        graph.Debugger = session;
        try
        {
            var run = graph.ExecutePhaseAsync(start, new(), timeout.Token);
            await cleared.Task.WaitAsync(timeout.Token);
            Assert.IsFalse(editor.IsDebugPaused);
            Assert.IsFalse(condition.IsDebugCurrent);
            Assert.IsTrue(editor.ShowDebugText, "A condition timeout resumes the same debugging session.");
            Assert.IsNull(editor.DebugWatch);
            Assert.IsFalse(session.IsPaused);
            Assert.AreNotEqual(NodeStatus.Verified, done.Status);
            release.SetResult();
            await run;
            Assert.AreEqual(NodeStatus.Verified, done.Status);
        }
        finally
        {
            release.TrySetResult();
            graph.Debugger = null;
            WeakReferenceMessenger.Default.UnregisterAll(editor);
        }
    }

    [TestMethod]
    public async Task Watch_HidesTextByDefault_ExplicitRevealStillSuppressesHiddenOutputsAndBoundsText()
    {
        using var graph = ScenarioGraphEditing.Create();
        graph.Values.Add("count", new CustomScenarioValue(typeof(int), 17));
        graph.TempValue.Add("message", new CustomScenarioValue(typeof(string), "hello" + new string('x', 600) + "tail"));
        graph.Values.Add("credential", new CustomScenarioValue(typeof(string), "never-display"));
        graph.TempValue.Add("list", new CustomScenarioValue(typeof(string[]), new[] { "never-display", "visible" }));
        graph.Values.Add("numbers", new CustomScenarioValue(typeof(int[]), new[] { 1, 2, 3, 4, 5, 6, 7 }));
        var start = (ScenarioMethodNode)graph.Nodes[0];
        start.Output.Add(new ConnectorItem
        {
            Source = start, ConnectorType = ConnectorType.Output, HidePreview = true,
            InputObject = new CustomScenarioValue(typeof(string), "never-display")
        });
        var session = new ScenarioDebugger();
        session.Pause();
        var waiting = session.PauseAtNodeAsync(start, graph, CancellationToken.None, completed: true);
        try
        {
            var masked = session.Watch(false)!.Groups.SelectMany(g => g.Values).Where(v => v.Name != "—").ToDictionary(v => v.Name, v => v.Preview);
            Assert.AreEqual("17", masked["count"].Summary);
            Assert.AreEqual("••••", masked["message"].Summary);
            Assert.IsFalse(masked["message"].CanCopy);
            Assert.AreEqual("[0] ••••\n[1] ••••", masked["list"].Detail);
            StringAssert.Contains(masked["numbers"].Detail, "[5] 6");
            Assert.DoesNotContain("[6] 7", masked["numbers"].Detail);
            var revealed = session.Watch(true)!.Groups.SelectMany(g => g.Values).ToArray();
            Assert.AreEqual("[0] ••••\n[1] visible", revealed.Single(v => v.Name == "list").Preview.Detail);
            var message = revealed.Single(v => v.Name == "message").Preview;
            StringAssert.StartsWith(message.Summary, "hello");
            Assert.DoesNotContain("tail", message.Summary);
            StringAssert.EndsWith(message.Detail, "tail");
            foreach (var row in revealed) Assert.DoesNotContain("never-display", row.Preview.ToString());
        }
        finally
        {
            session.Resume(ScenarioDebugAction.Continue);
            await waiting;
        }
        Assert.IsNull(session.Watch(showText: true));
    }

    [TestMethod]
    public async Task Watch_UsesPublishedConverterOnceAndProtectsHeaderAliasesAndKnot()
    {
        using var graph = ScenarioGraphEditing.Create();
        var start = (ScenarioMethodNode)graph.Nodes[0];
        var headers = new Dictionary<string, object?> { ["Authorization"] = "never-display" };
        var hidden = new ConnectorItem { Source = start, ConnectorType = ConnectorType.Output, HidePreview = true,
            InputObject = new CustomScenarioValue(headers.GetType(), headers) };
        start.Output.Add(hidden);
        var knot = new KnotNodeViewModel();
        knot.Connector = new ConnectorItem { Source = knot, ConnectorType = ConnectorType.Both,
            InputObject = new CustomScenarioValue(headers.GetType(), headers) };
        graph.Nodes.Add(knot);
        graph.Connections.Add(new ConnectionItem { Source = hidden, Target = knot.Connector });
        graph.Values.Add("alias", new CustomScenarioValue(headers.GetType(), headers));
        var calls = 0;
        CustomScenarioGlobe.ToolTipConverters.Add(typeof(ScenarioDebuggerTests), _ => { calls++; return "converted"; });
        var session = new ScenarioDebugger();
        start.Status = NodeStatus.Verified;
        var waiting = session.PauseAtNodeAsync(start, graph, default, completed: true);
        try
        {
            var output = new ConnectorItem { Source = start, Title = "sample", ConnectorType = ConnectorType.Output,
                InputObject = new CustomScenarioValue(GetType(), this), Preview = ScenarioPreview.Create(this) };
            start.Output.Add(output);
            Assert.AreEqual("••••", session.Watch(false)!.Port(output).Preview.Summary);
            var watch = session.Watch(true)!;
            Assert.AreEqual("converted", watch.Port(output).Preview.Summary);
            Assert.AreSame(watch.Port(output), watch.Groups.SelectMany(g => g.Values).Single(v => v.Name == "sample"));
            Assert.AreEqual(1, calls);
            Assert.IsFalse(watch.Port(knot.Connector).Preview.CanCopy);
            Assert.AreEqual("••••", watch.Groups.SelectMany(g => g.Values).Single(v => v.Name == "alias").Preview.Summary);
        }
        finally
        {
            CustomScenarioGlobe.ToolTipConverters.Remove(GetType());
            session.Resume(ScenarioDebugAction.Continue);
            await waiting;
        }
    }

    [TestMethod]
    public async Task PreviousOutput_AfterResetHonorsDisclosureAndKeepsHiddenValuesMasked()
    {
        using var graph = ScenarioGraphEditing.Create();
        var node = (ScenarioMethodNode)graph.Nodes[0];
        var text = new ConnectorItem { Source = node, ConnectorType = ConnectorType.Output, Title = "path",
            InputObject = new CustomScenarioValue(typeof(string), "first") };
        var password = new ConnectorItem { Source = node, ConnectorType = ConnectorType.Output, Title = "password", HidePreview = true,
            InputObject = new CustomScenarioValue(typeof(string), "never-display") };
        node.Output.Add(text);
        node.Output.Add(password);
        var session = new ScenarioDebugger();
        session.RecordCompletion(graph, node, null);
        text.InputObject.Value = "second";
        session.RecordCompletion(graph, node, null);
        node.ResetData();
        session.Pause();
        var waiting = session.PauseAtNodeAsync(node, graph, default);
        try
        {
            foreach (var reveal in new[] { false, true, false })
            {
                var watch = session.Watch(reveal)!;
                var values = watch.Groups[0].Values;
                Assert.AreEqual(reveal ? "first → second" : "•••• → ••••", values[0].Change);
                Assert.AreEqual(reveal ? "second" : null, values[0].Preview.CopyText);
                Assert.AreEqual("••••", values[1].Preview.Summary);
                Assert.IsFalse(values[1].Preview.CanCopy);
                Assert.IsNull(values[1].Change);
                Assert.AreEqual(Lang.Get("lang.kitopia.editor.debug_pending"), watch.Port(text).Preview.Summary);
            }
        }
        finally
        {
            session.Resume(ScenarioDebugAction.Continue);
            await waiting;
        }
    }

    [TestMethod]
    public void Inspect_DistinguishesEmptyAndReleasedValues_AndNeverEnumeratesLazyObjects()
    {
        static ScenarioPreview Inspect(object? value) => ScenarioPreview.Inspect(value, null, true, _ => false);
        Assert.AreEqual("null", Inspect(null).Summary);
        Assert.AreEqual("\"\"", Inspect("").Summary);
        Assert.AreEqual("[]", Inspect(Array.Empty<int>()).Summary);
        Assert.AreEqual("{}", Inspect(new Dictionary<string, object?>()).Summary);
        StringAssert.Contains(Inspect("{\"a\":1}").Detail, "\n");
        Assert.IsNotNull(Inspect("#ff0000").Swatch);
        var enumerated = false;
        IEnumerable<int> Lazy()
        {
            enumerated = true;
            yield return 1;
        }
        Assert.IsFalse(Inspect(Lazy()).CanCopy);
        Assert.IsFalse(enumerated);
        var image = new OpenCvSharp.Mat();
        image.Dispose();
        Assert.AreEqual(Lang.Get("lang.kitopia.editor.debug_released"), Inspect(image).Summary);
    }

    [TestMethod]
    public async Task Editor_InspectResult_ExpandsValuesAndKeepsTextUntilSessionEnds()
    {
        await HeadlessTest.RunAsync(async () =>
        {
            using var services = ScenarioPersistenceTests.CreateServices();
            var previous = ServiceManager.Services;
            ServiceManager.Services = services;
            var editor = new TaskEditorViewModel();
            using var graph = editor.Scenario;
            graph.Name = "inspect-test-" + graph.Uuid;
            var node = new ScenarioMethod(ScenarioMethodType.Expression).GenerateNode();
            node.Location = new Point(320, 140);
            node.Input[2].InputObject.Value = 33d;
            node.Input[3].InputObject.Value = 9d;
            node.HasBreakpoint = true;
            graph.Nodes.Add(node);
            editor.Connect(((ScenarioMethodNode)graph.Nodes[0]).Output[0], node.Input[0], false);
            graph.Values.Add("result", new CustomScenarioValue(typeof(double), 0d));
            var assign = new ScenarioMethod(ScenarioMethodType.VariableSet) { ValueName = "result", ValueDataType = typeof(double) }.GenerateNode();
            var call = new ScenarioMethod(ScenarioMethodType.Call).GenerateNode();
            var definition = new ScenarioMethod(ScenarioMethodType.Function).GenerateNode();
            var ret = new ScenarioMethod(ScenarioMethodType.FunctionReturn).GenerateNode();
            call.HasBreakpoint = ret.HasBreakpoint = true;
            foreach (var item in new[] { assign, call, definition, ret })
            {
                item.Location = new Point(graph.Nodes.Count * 280, 420);
                graph.Nodes.Add(item);
            }
            editor.Connect(node.Output[0], assign.Input[0], false);
            editor.Connect(node.Output[1], assign.Input[1], false);
            editor.Connect(assign.Output[0], call.Input[0], false);
            editor.Connect(definition.Output[0], ret.Input[0], false);
            editor.Connect(definition.Output[1], ret.Input[1], false);
            var stops = Channel.CreateUnbounded<ScenarioNodeBase>();
            editor.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(editor.DebugNode) && editor.DebugNode != null)
                    stops.Writer.TryWrite(editor.DebugNode);
            };
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var window = new TaskEditor { DataContext = editor, Width = 1280, Height = 800 };
            try
            {
                window.Show();
                var panel = window.GetVisualDescendants().OfType<DebugPanel>().Single();
                var inspect = panel.FindControl<Button>("InspectResult")!;
                var watch = panel.FindControl<ItemsControl>("DebugValues")!;
                bool Visible(string text) => watch.GetVisualDescendants().OfType<TextBlock>()
                    .Any(t => t.Text == text && t.IsEffectivelyVisible);
                editor.IsModified = true;
                var run = editor.StartDebugCommand.ExecuteAsync(null);
                Assert.AreSame(node, await stops.Reader.ReadAsync(timeout.Token));
                Assert.IsTrue(editor.IsModified);
                Assert.IsFalse(File.Exists(KitopiaPaths.GetCustomScenarioFilePath(graph.Uuid)));
                Assert.IsFalse(CustomScenarioManger.CustomScenarios.Contains(graph));
                Assert.IsNull(services.GetRequiredService<IActionRegistry>().Find(graph.Definition.Id));
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(inspect.IsEffectivelyVisible);
                Assert.IsTrue(watch.IsEffectivelyVisible);
                Assert.IsTrue(Visible("33"));
                var main = panel.FindControl<TextBlock>("MainFrame")!;
                var frames = panel.FindControl<ComboBox>("Frames")!;
                Assert.IsTrue(main.IsEffectivelyVisible && !frames.IsEffectivelyVisible);
                Assert.AreEqual(Lang.Get("lang.kitopia.editor.debug_main"), main.Text);
                foreach (var theme in new[] { ThemeVariant.Dark, ThemeVariant.Light })
                {
                    window.RequestedThemeVariant = theme;
                    Dispatcher.UIThread.RunJobs();
                    var title = watch.GetVisualDescendants().OfType<TextBlock>().First(t => t.Name == "GroupTitle");
                    Assert.IsTrue(title.IsEffectivelyVisible);
                    Assert.AreEqual(Color.Parse(theme == ThemeVariant.Dark ? "#D1D5DB" : "#4B5563"), ((ISolidColorBrush)title.Foreground!).Color);
                }
                var enabled = panel.GetVisualDescendants().OfType<CheckBox>().Single(c => c.Name == "BreakpointEnabled" && c.DataContext == node);
                Assert.IsTrue(enabled.IsEffectivelyVisible && enabled.IsChecked == true);
                enabled.SetCurrentValue(ToggleButton.IsCheckedProperty, false);
                Assert.IsTrue(node.BreakpointDisabled);
                enabled.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
                Assert.IsFalse(node.BreakpointDisabled);
                Assert.IsNotNull(editor.DebugWatch);
                var watchedValue = editor.DebugWatch.Port(node.Input[2]);
                var row = watch.GetVisualDescendants().OfType<ToggleButton>().Single(button =>
                    button.Name == "ValueRow" && ReferenceEquals(button.DataContext, watchedValue));
                Assert.AreEqual(true, row.IsChecked);
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(watch.GetVisualDescendants().OfType<NodePreviewTip>().Any(t => t.IsEffectivelyVisible && t.Expanded && t.Snapshot?.CopyText == "33"));
                row.SetCurrentValue(ToggleButton.IsCheckedProperty, false);
                var port = window.GetVisualDescendants().OfType<NodifyM.Avalonia.Controls.NodeOutput>()
                    .Single(p => p.DataContext == node.Output[1]);
                Assert.IsFalse(port.IsEffectivelyEnabled);
                Assert.IsTrue(ToolTip.GetShowOnDisabled(port));
                void Hover(Control target)
                {
                    var point = target.TranslatePoint(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), window)!.Value;
                    window.MouseMove(point);
                    Dispatcher.UIThread.RunJobs();
                    Assert.IsTrue(ToolTip.GetIsOpen(target), $"No hover at {point}, bounds {target.Bounds}, hit {window.GetVisualAt(point)}");
                }
                Hover(port);
                var tip = ((StackPanel)ToolTip.GetTip(port)!).Children.OfType<NodePreviewTip>().Single();
                Assert.AreSame(editor.DebugWatch, tip.Inspection);
                Assert.IsTrue(tip.Children.OfType<TextBlock>().Any(t => t.Text == Lang.Get("lang.kitopia.editor.debug_pending")));
                var input = window.GetVisualDescendants().OfType<NodifyM.Avalonia.Controls.NodeInput>().Single(p => p.DataContext == node.Input[2]);
                Hover(input);
                var inputTip = ((StackPanel)ToolTip.GetTip(input)!).Children.OfType<NodePreviewTip>().Single();
                Assert.IsTrue(inputTip.Children.OfType<TextBlock>().Any(t => t.Text == "33"));
                window.MouseMove(new Point(10, 10));
                var reveal = panel.FindControl<CheckBox>("RevealText")!;
                Assert.AreEqual(false, reveal.IsChecked);
                reveal.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(Visible("x + y"));
                inspect.Command!.Execute(inspect.CommandParameter);
                Assert.AreSame(node, await stops.Reader.ReadAsync(timeout.Token));
                Dispatcher.UIThread.RunJobs();
                Assert.IsFalse(inspect.IsEffectivelyVisible);
                Assert.AreEqual(true, reveal.IsChecked);
                Assert.IsTrue(Visible("x + y"));
                Assert.IsTrue(Visible("42"));
                Hover(port);
                Assert.IsTrue(tip.Children.OfType<TextBlock>().Any(t => t.Text == "42"));
                ToolTip.SetIsOpen(port, false);
                editor.ResumeDebugCommand.Execute(ScenarioDebugAction.Step);
                Assert.AreSame(assign, await stops.Reader.ReadAsync(timeout.Token));
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(true, reveal.IsChecked);
                Assert.IsNotNull(node.Title);
                Assert.IsTrue(Visible(Lang.Format("lang.kitopia.editor.debug_previous", Lang.Get(node.Title))));
                Assert.AreEqual("42", editor.DebugWatch!.Groups[0].Values.Single().Preview.Summary);
                editor.ResumeDebugCommand.Execute(ScenarioDebugAction.Continue);
                Assert.AreSame(call, await stops.Reader.ReadAsync(timeout.Token));
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(Visible(Lang.Get("lang.kitopia.editor.debug_changes")));
                Assert.IsTrue(Visible("0 → 42"));
                Assert.AreEqual(true, reveal.IsChecked);
                editor.ResumeDebugCommand.Execute(ScenarioDebugAction.Continue);
                Assert.AreSame(ret, await stops.Reader.ReadAsync(timeout.Token));
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(frames.IsEffectivelyVisible && !main.IsEffectivelyVisible);
                Assert.AreEqual("f", frames.SelectedItem);
                Assert.IsTrue(frames.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "f" && t.IsEffectivelyVisible));
                frames.SetCurrentValue(ComboBox.SelectedIndexProperty, 1);
                Dispatcher.UIThread.RunJobs();
                Assert.AreSame(call, editor.DebugWatch!.CanvasNode);
                Assert.AreEqual(true, reveal.IsChecked);
                Assert.IsTrue(frames.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == main.Text && t.IsEffectivelyVisible));
                editor.ResumeDebugCommand.Execute(ScenarioDebugAction.Continue);
                await run.WaitAsync(timeout.Token);
                Assert.IsFalse(editor.IsDebugging);
                Assert.IsFalse(editor.ShowDebugText);
                Assert.IsNull(editor.DebugWatch);
                var nextRun = editor.StartDebugCommand.ExecuteAsync(null);
                Assert.AreSame(node, await stops.Reader.ReadAsync(timeout.Token));
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(false, reveal.IsChecked);
                Assert.IsFalse(Visible("x + y"));
                reveal.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
                editor.StartDebugCommand.Cancel();
                await nextRun.WaitAsync(timeout.Token);
                Assert.IsFalse(editor.ShowDebugText);
                Assert.IsNull(editor.DebugWatch);
            }
            finally
            {
                editor.StartDebugCommand.Cancel();
                if (editor.StartDebugCommand.ExecutionTask is { } running) await running;
                editor.IsModified = false;
                window.Close();
                WeakReferenceMessenger.Default.UnregisterAll(editor);
                CustomScenarioManger.CustomScenarios.Remove(graph);
                File.Delete(KitopiaPaths.GetCustomScenarioFilePath(graph.Uuid));
                ServiceManager.Services = previous;
            }
            return true;
        });
    }

    [TestMethod]
    public async Task Editor_BreakpointsDoNotDirtyOrSerialize_PreviewCannotStartDebugging()
    {
        await HeadlessTest.RunAsync(async () =>
        {
            var previous = ServiceManager.Services;
            using var services = ScenarioPersistenceTests.CreateServices();
            ServiceManager.Services = services;
            var editor = new TaskEditorViewModel();
            using var scenario = editor.Scenario;
            var window = new TaskEditor { DataContext = editor, Width = 1280, Height = 800 };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var node = editor.Graph.Nodes[0];
                var toggle = window.GetVisualDescendants().OfType<ToggleButton>()
                    .Single(button => button.Name == "Breakpoint" && button.DataContext == node);
                Assert.IsTrue(toggle.IsEffectivelyVisible);
                editor.IsModified = false;
                toggle.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
                Assert.IsTrue(node.HasBreakpoint);
                node.IsDebugCurrent = true;
                node.BreakpointDisabled = true;
                Assert.IsFalse(editor.IsModified);
                var json = JsonSerializer.Serialize(scenario, ConfigManger.DefaultOptions);
                Assert.DoesNotContain(nameof(ScenarioNodeBase.HasBreakpoint), json);
                Assert.DoesNotContain(nameof(ScenarioNodeBase.IsDebugCurrent), json);
                Assert.DoesNotContain(nameof(ScenarioNodeBase.BreakpointDisabled), json);
                editor.ClearBreakpointsCommand.Execute(null);
                Assert.IsFalse(node.BreakpointDisabled);
                Assert.IsFalse(node.HasBreakpoint);
                Assert.IsEmpty(editor.Breakpoints);
                editor.IsPreview = true;
                Dispatcher.UIThread.RunJobs();
                Assert.IsFalse(toggle.IsEffectivelyVisible);
                await editor.StartDebugCommand.ExecuteAsync(null);
                Assert.IsFalse(editor.CanEdit);
                Assert.IsFalse(editor.IsDebugging);
                Assert.AreEqual(default, scenario.LastRun);
            }
            finally
            {
                editor.IsModified = false;
                window.Close();
                WeakReferenceMessenger.Default.UnregisterAll(editor);
                ServiceManager.Services = previous;
            }
            return true;
        });
    }
}
