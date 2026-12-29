using System.Reflection;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Messaging;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Features.CustomScenario.Services;
using Kitopia.Desktop.Features.CustomScenario.ViewModels;
using Kitopia.Desktop.Features.CustomScenario.ViewModels.TaskEditor;
using Kitopia.Desktop.Features.Services;
using Kitopia.Desktop.Features.Mcp;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Services.Plugin;
using Kitopia.Desktop.Features.Search;
using Kitopia.Desktop.Features.Utils;
using Kitopia.Desktop.Platform.Windows.AppTools;
using Kitopia.Desktop.Pages;
using Kitopia.Desktop.Services;
using Kitopia.Desktop.Windows;
using Kitopia.Desktop.Windows.TaskEditors;
using Kitopia.Feature.Localization;
using KitopiaEx.CustomScenarioMethods;
using KitopiaEx.ImageCompression;
using Microsoft.Extensions.DependencyInjection;
using NodifyM.Avalonia.Controls;
using PluginCore;
using PluginCore.CustomScenario;
using PluginCore.CustomScenario.Attribute.Scenario;
using Image = Avalonia.Controls.Image;
using Rect = Avalonia.Rect;
using Scenario = Kitopia.Desktop.Features.CustomScenario.CustomScenario;

namespace KitopiaTest.CustomScenario;

[TestClass]
[DoNotParallelize]
public sealed class TaskEditorLayoutTests
{
    [TestMethod]
    public async Task Canvas_AlignmentLines_AreLocalToEachWindow()
    {
        await HeadlessTest.RunAsync(() =>
        {
            var first = new TaskEditor();
            var second = new TaskEditor();
            try
            {
                var firstCanvas = first.FindControl<NodifyEditor>("Editor")!;
                var secondCanvas = second.FindControl<NodifyEditor>("Editor")!;
                Assert.AreNotSame(firstCanvas.AlignmentLine, secondCanvas.AlignmentLine);
            }
            finally
            {
                second.Close();
                first.Close();
            }
            return Task.FromResult(true);
        });
    }

    [TestMethod]
    public async Task Canvas_ChordRecorder_CancelKeepsValueAndSaveUpdatesGesture()
    {
        await HeadlessTest.RunAsync(async () =>
        {
            using var services = new ServiceCollection().BuildServiceProvider();
            var model = new TaskEditorViewModel();
            var window = new TaskEditor { DataContext = model, Width = 1280, Height = 800 };
            try
            {
                var method = typeof(KeyboardSimulation).GetMethod(nameof(KeyboardSimulation.Chord))!;
                var node = new ScenarioMethod(method, new PluginLocalInfo(), method.GetCustomAttribute<ScenarioMethodAttribute>()!,
                    ScenarioMethodType.PluginMethod, services).GenerateNode();
                node.Location = new Point(320, 30);
                model.Graph.Nodes.Add(node);
                var port = node.Input.Single(input => input.BindingName == "gesture");
                port.InputObject.Value = "Ctrl+K";
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var button = window.GetVisualDescendants().OfType<Button>()
                    .Single(b => b.DataContext == port && Equals(b.Content, "…"));
                Assert.IsTrue(button.IsEffectivelyVisible);
                foreach (var save in new[] { false, true })
                {
                    var opened = new TaskCompletionSource<HotKeyEditorWindow>(TaskCreationOptions.RunContinuationsAsynchronously);
                    using var handler = Window.WindowOpenedEvent.AddClassHandler<HotKeyEditorWindow>((w, _) => opened.TrySetResult(w));
                    button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    var recorder = await opened.Task.WaitAsync(TimeSpan.FromSeconds(3));
                    recorder.FindControl<Border>("MouseCaptureArea")!.Focus();
                    recorder.KeyPress(Key.S, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.S, "s");
                    if (save) recorder.FindControl<Button>("SaveButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    else recorder.Close();
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                    if (!save) Assert.AreEqual("Ctrl+K", port.InputObject.Value);
                }
                Assert.AreEqual(new KeyGesture(Key.S, KeyModifiers.Control | KeyModifiers.Shift),
                    KeyGesture.Parse((string)port.InputObject.Value!));
                return true;
            }
            finally
            {
                model.IsModified = false;
                window.Close();
                WeakReferenceMessenger.Default.UnregisterAll(model);
                model.Scenario.Dispose();
            }
        });
    }

    [TestMethod]
    public void AutoArrange_MergedInputsAndCyclicComponent_SeparatesFlowsWithoutChangingEdges()
    {
        var editor = new TaskEditorViewModel();
        using var graph = editor.Graph;
        var start = graph.Nodes[0];
        var repeat = graph.Nodes[1];
        var middle = new ScenarioMethodNode();
        var merge = new ScenarioMethodNode();
        var other = new ScenarioMethodNode();
        var tail = new ScenarioMethodNode();
        graph.Nodes.Insert(1, tail);
        graph.Nodes.Add(merge);
        graph.Nodes.Add(other);
        graph.Nodes.Add(middle);
        void Link(ScenarioNodeBase from, ScenarioNodeBase to)
        {
            graph.Connections.Add(new ConnectionItem
            {
                Source = new ConnectorItem { Source = from, ConnectorType = ConnectorType.Output, InputObject = new CustomScenarioValue(typeof(int), 1) },
                Target = new ConnectorItem { Source = to, InputObject = new CustomScenarioValue(typeof(int), 0) }
            });
        }
        Link(start, merge);
        Link(start, middle);
        Link(middle, merge);
        Link(repeat, other);
        Link(other, repeat);
        Link(repeat, tail);
        var sizes = graph.Nodes.ToDictionary(n => n, n => new Size(n == middle ? 520 : 180, 100));
        var edges = graph.Connections.ToArray();
        editor.ArrangeNodes(sizes);
        Assert.IsTrue(middle.Location.X > start.Location.X + sizes[start].Width);
        Assert.IsTrue(merge.Location.X > middle.Location.X + sizes[middle].Width);
        Assert.IsTrue(repeat.Location.Y > merge.Location.Y + sizes[merge].Height);
        Assert.IsTrue(other.Location.X > repeat.Location.X + sizes[repeat].Width);
        Assert.IsTrue(tail.Location.X > repeat.Location.X + sizes[repeat].Width);
        CollectionAssert.AreEqual(edges, graph.Connections.ToArray());
        WeakReferenceMessenger.Default.UnregisterAll(editor);
    }

    [TestMethod]
    public void AutoArrange_ForkAtRowBoundary_KeepsBothBranchesWithFork()
    {
        var editor = new TaskEditorViewModel();
        using var graph = editor.Graph;
        var chain = new List<ScenarioMethodNode> { (ScenarioMethodNode)graph.Nodes[0] };
        for (var i = 1; i < 12; i++)
        {
            var next = new ScenarioMethod(ScenarioMethodType.OneToTwo).GenerateNode();
            graph.Nodes.Add(next);
            editor.Connect(chain[^1].Output[0], next.Input[0], false);
            chain.Add(next);
        }
        var fork = chain[5];
        var branch = new ScenarioMethod(ScenarioMethodType.OneToTwo).GenerateNode();
        graph.Nodes.Add(branch);
        editor.Connect(fork.Output[1], branch.Input[0], false);
        editor.ArrangeNodes(graph.Nodes.ToDictionary(node => node, _ => new Size(180, 100)), new Size(1500, 500));
        Assert.IsTrue(chain[^1].Location.Y > chain[0].Location.Y);
        Assert.IsTrue(chain[6].Location.X > fork.Location.X);
        Assert.AreEqual(chain[6].Location.X, branch.Location.X);
        Assert.IsTrue(chain[6].Location.Y < fork.Location.Y && fork.Location.Y < branch.Location.Y);
        WeakReferenceMessenger.Default.UnregisterAll(editor);
    }

    [TestMethod]
    public async Task AutoArrange_LongChain_WrapsInReadingOrderAndRoutesBetweenRows()
    {
        await HeadlessTest.RunAsync(() =>
        {
            var editor = new TaskEditorViewModel();
            var window = new TaskEditor { WindowState = WindowState.Normal, Width = 1280, Height = 800, DataContext = editor };
            try
            {
                var graph = editor.Graph;
                var previous = (ScenarioMethodNode)graph.Nodes[0];
                for (var i = 0; i < 23; i++)
                {
                    var next = new ScenarioMethod(ScenarioMethodType.OneToTwo).GenerateNode();
                    graph.Nodes.Add(next);
                    editor.Connect(previous.Output[0], next.Input[0], false);
                    previous = next;
                }
                var edges = graph.Connections.ToArray();
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var button = window.FindControl<Button>("ArrangeNodesButton")!;
                var canvas = window.FindControl<NodifyEditor>("Editor")!;
                var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
                void Arrange()
                {
                    window.MouseMove(point);
                    window.MouseDown(point, MouseButton.Left);
                    window.MouseUp(point, MouseButton.Left);
                    Dispatcher.UIThread.RunJobs();
                }
                Arrange();
                var boxes = canvas.GetVisualDescendants().OfType<BaseNode>().ToDictionary(v =>
                    (ScenarioNodeBase)v.DataContext!, v => new Rect(v.Location, v.Bounds.Size));
                Assert.AreEqual(25, boxes.Count);
                Assert.AreEqual(23, edges.Length);
                var singleWidth = boxes.Values.Sum(box => box.Width) + (edges.Length - 1) * 96;
                Assert.IsTrue(boxes.Values.Max(b => b.Right) < singleWidth / 2);
                Assert.IsTrue(canvas.Zoom > 2 * ((Control)canvas.Parent!).Bounds.Width / singleWidth);
                foreach (var (node, box) in boxes)
                    Assert.IsFalse(boxes.Any(p => p.Key != node && p.Value.Intersects(box)));
                var wraps = 0;
                var lines = canvas.GetVisualDescendants().OfType<ScenarioConnection>().ToDictionary(c => (ConnectionItem)c.DataContext!);
                foreach (var edge in edges)
                {
                    var from = boxes[edge.Source.Source];
                    var to = boxes[edge.Target.Source];
                    if (to.Left > from.Right) continue;
                    Assert.IsTrue(to.Top > from.Bottom);
                    var geometry = lines[edge].DefiningGeometry!;
                    var lane = (from.Bottom + to.Top) / 2;
                    var pen = new Avalonia.Media.Pen(Avalonia.Media.Brushes.Black, 4);
                    Assert.IsTrue(Enumerable.Range(8, 35).Any(d => geometry.StrokeContains(pen, new Point(from.Center.X, lane - d))));
                    Assert.IsTrue(Enumerable.Range(8, 35).Any(d => geometry.StrokeContains(pen, new Point(to.Center.X, lane + d))));
                    Assert.IsFalse(geometry.StrokeContains(pen, new Point(from.Center.X, lane)));
                    Assert.IsFalse(geometry.StrokeContains(pen, new Point(to.Center.X, lane)));
                    wraps++;
                }
                Assert.IsTrue(wraps >= 2);
                var aligned = lines.Values.First(line => line.Target.X > line.Source.X && line.Target.Y == line.Source.Y);
                var midpoint = new Point((aligned.Source.X + aligned.Target.X) / 2, aligned.Source.Y);
                var thin = new Avalonia.Media.Pen(Avalonia.Media.Brushes.Black, 2);
                Assert.IsFalse(aligned.DefiningGeometry!.StrokeContains(thin, midpoint));
                Assert.IsTrue(Enumerable.Range(4, 10).Any(d => aligned.DefiningGeometry.StrokeContains(thin,
                    midpoint.WithY(midpoint.Y - d))));
                editor.IsModified = false;
                Arrange();
                Assert.IsFalse(editor.IsModified);
                foreach (var (node, box) in boxes) Assert.AreEqual(box.Position, node.Location);
                CollectionAssert.AreEqual(edges, graph.Connections.ToArray());

                // Drag away from the canvas edges, where Nodify intentionally auto-pans.
                var wrap = edges.Where(e => boxes[e.Target.Source].Left < boxes[e.Source.Source].Left).ElementAt(1);
                var moved = wrap.Source.Source;
                var view = canvas.GetVisualDescendants().OfType<BaseNode>().Single(v => v.DataContext == moved);
                var origin = view.TranslatePoint(new Point(50, 15), window)!.Value;
                var destination = origin.WithX(origin.X - 18);
                var camera = (canvas.Zoom, canvas.OffsetX, canvas.OffsetY);
                window.MouseMove(origin);
                window.MouseDown(origin, MouseButton.Left);
                window.MouseMove(destination, RawInputModifiers.LeftMouseButton);
                window.MouseUp(destination, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                Assert.AreNotEqual(boxes[moved].Position, moved.Location);
                Assert.AreEqual(camera, (canvas.Zoom, canvas.OffsetX, canvas.OffsetY));
                var between = (boxes[moved].Bottom + boxes[wrap.Target.Source].Top) / 2;
                var stroke = new Avalonia.Media.Pen(Avalonia.Media.Brushes.Black, 4);
                Assert.IsTrue(Enumerable.Range(8, 35).Any(d => lines[wrap].DefiningGeometry!.StrokeContains(stroke,
                    new Point(boxes[wrap.Target.Source].Center.X, between + d))));
            }
            finally
            {
                editor.IsModified = false;
                window.Close();
                WeakReferenceMessenger.Default.UnregisterAll(editor);
                editor.Scenario.Dispose();
            }
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public async Task ConnectionEdits_RefreshRequiredInputOnCanvasWithoutRunning()
    {
        await HeadlessTest.RunAsync(() =>
        {
            var editor = new TaskEditorViewModel();
            using var graph = editor.Graph;
            var window = new TaskEditor { WindowState = WindowState.Normal, Width = 1280, Height = 720, DataContext = editor };
            try
            {
                var branch = new ScenarioMethod(ScenarioMethodType.Condition).GenerateNode();
                branch.Location = new Point(360, 50);
                graph.Nodes.Add(branch);
                editor.InputValues.Add("flag", new CustomScenarioValue(typeof(bool), null!));
                var start = (ScenarioMethodNode)graph.Nodes[0];
                editor.Connect(start.Output[0], branch.Input[0]);
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var view = window.FindControl<NodifyEditor>("Editor")!.GetVisualDescendants().OfType<Node>()
                    .Single(n => n.DataContext == branch);
                var footer = view.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "NodeFooterBorder");
                Assert.AreEqual(NodeStatus.Error, branch.Status);
                Assert.IsTrue(footer.GetVisualDescendants().OfType<TextBlock>().Any(t =>
                    t.IsEffectivelyVisible && !string.IsNullOrEmpty(t.Text) && t.Text == branch.RunError));

                editor.Connect(start.Output.Single(p => p.BindingName == "flag"), branch.Input[1]);
                Dispatcher.UIThread.RunJobs();
                Assert.IsFalse(footer.IsEffectivelyVisible);
                Assert.AreEqual(NodeStatus.PreliminaryVerified, branch.Status);
                editor.InputValues.Remove("flag");
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(NodeStatus.Error, branch.Status);
                Assert.IsTrue(footer.IsEffectivelyVisible);
                editor.DisconnectConnectorCommand.Execute(branch.Input[0]);
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(NodeStatus.Unverified, branch.Status);
                Assert.IsNull(branch.RunError);
                Assert.IsFalse(footer.IsEffectivelyVisible);
                Assert.AreEqual(default, graph.LastRun);
            }
            finally
            {
                editor.IsModified = false;
                window.Close();
                WeakReferenceMessenger.Default.UnregisterAll(editor);
            }
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public async Task ScenarioIcon_FirstSelectionAndReplacement_UpdateOpenEditorAndManager()
    {
        await HeadlessTest.RunAsync(async () =>
        {
            using var services = new ServiceCollection().AddSingleton<IAppToolService, AppToolService>().BuildServiceProvider();
            ServiceManager.Services = services;
            var model = new TaskEditorViewModel();
            using var scenario = model.Scenario;
            var path = KitopiaPaths.GetCustomScenarioIconPath(scenario.Uuid);
            CustomScenarioManger.CustomScenarios.Add(scenario);
            var manager = new Window
            {
                Content = new CustomScenariosManagerPage { DataContext = new CustomScenariosManagerPageViewModel() }
            };
            var editor = new TaskEditor { DataContext = model, Width = 1280, Height = 800 };
            try
            {
                manager.Show();
                editor.Show();
                Dispatcher.UIThread.RunJobs();
                var card = manager.GetVisualDescendants().OfType<Image>().Single(image => image.DataContext == scenario);
                var button = editor.GetVisualDescendants().OfType<Button>().Single(b => b.Command == model.ChangeIconCommand);
                var preview = (Image)button.Content!;
                var title = editor.GetVisualDescendants().OfType<Image>().Single(image => image.Width == 16 && image.DataContext == model);
                Assert.IsNull(scenario.Icon);
                model.IsModified = false;
                foreach (var height in new[] { 64, 32 })
                {
                    using var bitmap = new SkiaSharp.SKBitmap(64, height);
                    bitmap.Erase(SkiaSharp.SKColors.Blue);
                    using var png = bitmap.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
                    using var input = png.AsStream();
                    var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    scenario.PropertyChanged += (_, args) =>
                    {
                        if (args.PropertyName == nameof(scenario.Icon) && scenario.Icon != null) loaded.TrySetResult();
                    };
                    await model.SaveIconAsync(input);
                    await loaded.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Dispatcher.UIThread.RunJobs();
                    Assert.IsNotNull(scenario.Icon);
                    Assert.AreEqual(new PixelSize(64, height), scenario.Icon.PixelSize);
                    Assert.AreSame(scenario.Icon, preview.Source);
                    Assert.AreSame(scenario.Icon, title.Source);
                    Assert.AreSame(scenario.Icon, card.Source);
                    Assert.IsFalse(model.IsModified, "The icon is already saved separately from the graph.");
                }
            }
            finally
            {
                model.IsModified = false;
                editor.Close();
                manager.Close();
                WeakReferenceMessenger.Default.UnregisterAll(model);
                CustomScenarioManger.CustomScenarios.Remove(scenario);
                File.Delete(path);
            }
        });
    }

    [TestMethod]
    public async Task ScenarioManager_InvalidScenarioCard_KeepsEditAccessibleAndShowsInlineError()
    {
        await HeadlessTest.RunAsync(() =>
        {
            var scenario = ScenarioGraphEditing.Create();
            scenario.Name = "归档剪贴板文件";
            scenario.Description = "读取剪贴板中的文件路径，并将文件批量移动到目录。";
            var branch = new ScenarioMethod(ScenarioMethodType.Condition).GenerateNode();
            scenario.Nodes.Add(branch);
            var start = (ScenarioMethodNode)scenario.Nodes[0];
            Assert.IsTrue(TaskEditorViewModel.TryConnect(scenario, start.Output[0], branch.Input[0], null));
            Assert.IsFalse(scenario.VerifyGraph());
            Assert.IsNotNull(scenario.InitError);
            var placeholder = new Scenario { Name = "文件归类", HasInit = false, InitError = "无法加载原始文件" };
            CustomScenarioManger.CustomScenarios.Add(scenario);
            CustomScenarioManger.CustomScenarios.Add(placeholder);
            var page = new CustomScenariosManagerPage { DataContext = new CustomScenariosManagerPageViewModel() };
            var window = new Window { Width = 540, Height = 460, Content = page };
            var previousServices = ServiceManager.Services;
            var model = new TaskEditorViewModel();
            using var original = model.Scenario;
            var editor = new TaskEditor { DataContext = model, WindowState = WindowState.Normal };
            using var services = new ServiceCollection().AddSingleton(editor)
                .AddSingleton<IPluginManger, Kitopia.Desktop.Features.PluginHost.Services.PluginMangerService>()
                .AddSingleton<IActionRegistry, ActionRegistry>()
                .AddSingleton<ITaskEditorOpenService, TaskEditorOpenService>().BuildServiceProvider();
            ServiceManager.Services = services;
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var error = window.GetVisualDescendants().OfType<TextBlock>()
                    .Single(text => text.Text == scenario.InitError);
                Assert.IsTrue(error.IsEffectivelyVisible);
                Assert.AreEqual(scenario.InitError, ToolTip.GetTip(error));
                Assert.IsInstanceOfType<SelectableTextBlock>(error);
                Assert.AreEqual(TextWrapping.Wrap, error.TextWrapping);
                Assert.AreEqual(0, error.MaxLines);
                Assert.AreEqual(TextTrimming.None, error.TextTrimming);
                var errorScroll = error.GetVisualAncestors().OfType<ScrollViewer>().First();
                Assert.IsTrue(errorScroll.MaxHeight <= 90 && errorScroll.Bounds.Height > 0);
                var toolbar = page.GetVisualDescendants().OfType<StackPanel>().Single(p => p.Classes.Contains("toolbar"));
                Assert.AreEqual(1, Grid.GetRow(toolbar));
                Assert.AreEqual(0, Grid.GetColumn(toolbar));
                var description = window.GetVisualDescendants().OfType<TextBlock>()
                    .Single(text => text.Text == scenario.Description);
                Assert.IsTrue(description.IsEffectivelyVisible);
                var buttons = window.GetVisualDescendants().OfType<Button>().ToArray();
                Button ActionFor(Scenario item, string key) => buttons.Single(button =>
                    button.CommandParameter == item && Equals(button.Content, Lang.Get("lang.kitopia." + key)));
                var editButton = ActionFor(scenario, "edit");
                Assert.IsTrue(editButton.IsEffectivelyVisible && editButton.IsEffectivelyEnabled);
                Assert.IsFalse(ActionFor(placeholder, "edit").IsEffectivelyVisible);
                foreach (var item in new[] { scenario, placeholder })
                {
                    Assert.IsTrue(ActionFor(item, "retry").IsEffectivelyVisible);
                    Assert.IsTrue(ActionFor(item, "open_file").IsEffectivelyVisible);
                    Assert.IsFalse(ActionFor(item, "run").IsEffectivelyVisible);
                    Assert.IsFalse(ActionFor(item, "upload").IsEffectivelyVisible);
                }
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                var point = editButton.TranslatePoint(new Point(editButton.Bounds.Width / 2, editButton.Bounds.Height / 2), window)!.Value;
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(editor.IsVisible);
                Assert.AreSame(scenario, model.Scenario);
                Assert.AreEqual(NodeStatus.Error, branch.Status);
                var editedBranch = (ScenarioMethodNode)model.Graph.Nodes[2];
                Assert.AreNotSame(branch, editedBranch);
                model.DisconnectConnectorCommand.Execute(editedBranch.Input[0]);
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(model.Graph.HasInit, model.Graph.InitError);
                Assert.IsFalse(scenario.HasInit);
                Assert.IsTrue(error.IsEffectivelyVisible);
                Assert.IsTrue(branch.Input[0].IsConnected);
                model.SaveCustomScenarioCommand.Execute(null);
                Dispatcher.UIThread.RunJobs();
                Assert.IsFalse(model.IsModified);
                Assert.IsTrue(scenario.HasInit, scenario.InitError);
                Assert.IsFalse(error.IsEffectivelyVisible);
                Assert.IsTrue(ActionFor(scenario, "run").IsEffectivelyVisible);
                Assert.IsTrue(ActionFor(scenario, "upload").IsEffectivelyVisible);
                Assert.IsFalse(ActionFor(scenario, "retry").IsEffectivelyVisible);

                // Saving the inverse edit must also refresh availability on the registered graph.
                var invalid = new ScenarioMethod(ScenarioMethodType.Condition).GenerateNode();
                model.Graph.Nodes.Add(invalid);
                var draftStart = (ScenarioMethodNode)model.Graph.Nodes[0];
                Assert.IsTrue(TaskEditorViewModel.TryConnect(model.Graph, draftStart.Output[0], invalid.Input[0], null));
                Assert.IsFalse(model.Graph.VerifyGraph());
                Assert.IsTrue(scenario.HasInit);
                model.SaveCustomScenarioCommand.Execute(null);
                Dispatcher.UIThread.RunJobs();
                Assert.IsFalse(model.IsModified);
                Assert.HasCount(3, scenario.Nodes);
                Assert.IsFalse(scenario.HasInit);
                Assert.IsNotNull(scenario.InitError);
                Assert.IsFalse(ActionFor(scenario, "run").IsEffectivelyVisible);
                Assert.IsTrue(ActionFor(scenario, "retry").IsEffectivelyVisible);
            }
            finally
            {
                try
                {
                    model.IsModified = false;
                    editor.Close();
                    page.DataContext = null;
                    window.Close();
                }
                finally
                {
                    WeakReferenceMessenger.Default.UnregisterAll(model);
                    ServiceManager.Services = previousServices;
                    CustomScenarioManger.CustomScenarios.Remove(scenario);
                    CustomScenarioManger.CustomScenarios.Remove(placeholder);
                    placeholder.Dispose();
                    scenario.Dispose();
                    File.Delete(KitopiaPaths.GetCustomScenarioFilePath(scenario.Uuid));
                }
            }
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public async Task DynamicOutputCount_ClampsAndResizesOnUiThread()
    {
        await HeadlessTest.RunAsync(() =>
        {
            var editor = new TaskEditorViewModel();
            using var graph = editor.Graph;
            var node = new ScenarioMethod(ScenarioMethodType.OneToMany).GenerateNode();
            graph.Nodes.Add(node);
            try
            {
                node.Input[1].InputObject.Value = 11;
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(10, node.Input[1].InputObject.Value);
                Assert.AreEqual(10, node.Output.Count);

                var branch = new ScenarioMethod(ScenarioMethodType.Condition).GenerateNode();
                graph.Nodes.Add(branch);
                editor.Connect(node.Output[9], branch.Input[0]);
                Assert.AreEqual(NodeStatus.Error, branch.Status);
                node.Input[1].InputObject.Value = 0;
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(1, node.Input[1].InputObject.Value);
                Assert.AreEqual(1, node.Output.Count);
                Assert.IsEmpty(graph.Connections);
                Assert.AreEqual(NodeStatus.Unverified, branch.Status);
                Assert.IsNull(branch.RunError);
                Assert.IsTrue(graph.HasInit, graph.InitError);
            }
            finally
            {
                editor.IsModified = false;
                WeakReferenceMessenger.Default.UnregisterAll(editor);
            }
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public async Task Connect_AfterArrange_RoutesNewDataWireWithoutMovingView()
    {
        await HeadlessTest.RunAsync(() =>
        {
            var editor = new TaskEditorViewModel();
            var window = new TaskEditor { WindowState = WindowState.Normal, Width = 1280, Height = 720, DataContext = editor };
            try
            {
                var graph = editor.Graph;
                var start = (ScenarioMethodNode)graph.Nodes[0];
                var middle = new ScenarioMethod(ScenarioMethodType.OneToTwo).GenerateNode();
                var end = new ScenarioMethod(ScenarioMethodType.Condition).GenerateNode();
                graph.Nodes.Add(middle);
                graph.Nodes.Add(end);
                var flag = new ConnectorItem
                {
                    Source = start, ConnectorType = ConnectorType.Output, Title = "Flag",
                    InputObject = new CustomScenarioValue(typeof(bool), false)
                };
                start.Output.Add(flag);
                editor.Connect(start.Output[0], middle.Input[0], false);
                editor.Connect(middle.Output[0], end.Input[0], false);
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var canvas = window.FindControl<NodifyEditor>("Editor")!;
                var button = window.FindControl<Button>("ArrangeNodesButton")!;
                button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                var positions = graph.Nodes.Select(n => n.Location).ToArray();
                var camera = (canvas.Zoom, canvas.OffsetX, canvas.OffsetY);

                editor.Connect(flag, end.Input[1], false);
                Dispatcher.UIThread.RunJobs();
                var line = canvas.GetVisualDescendants().OfType<ScenarioConnection>().Single(c =>
                    c.DataContext is ConnectionItem edge && edge.Source == flag);
                Assert.IsTrue(line.Opacity < 1);
                Assert.IsTrue(line.DefiningGeometry!.Bounds.Top < positions.Min(p => p.Y));
                Assert.AreEqual(camera, (canvas.Zoom, canvas.OffsetX, canvas.OffsetY));
                CollectionAssert.AreEqual(positions, graph.Nodes.Select(n => n.Location).ToArray());
            }
            finally
            {
                editor.IsModified = false;
                window.Close();
                WeakReferenceMessenger.Default.UnregisterAll(editor);
                editor.Scenario.Dispose();
            }
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public async Task Preview_ExistingRows_FitsAndRoutesWithoutRearranging()
    {
        await HeadlessTest.RunAsync(() =>
        {
            var editor = new TaskEditorViewModel { IsPreview = true };
            var window = new TaskEditor { WindowState = WindowState.Normal, Width = 1280, Height = 800, DataContext = editor };
            using var graph = editor.Graph;
            var start = (ScenarioMethodNode)graph.Nodes[0];
            var next = new ScenarioMethod(ScenarioMethodType.OneToTwo).GenerateNode();
            graph.Nodes.Add(next);
            Assert.IsTrue(TaskEditorViewModel.TryConnect(graph, start.Output[0], next.Input[0], null));
            start.Location = new Point(2100, 100);
            graph.Nodes[1].Location = new Point(100, 100);
            next.Location = new Point(100, 900);
            Dispatcher.UIThread.RunJobs(); // Drain changes made while constructing the source graph.
            var positions = graph.Nodes.Select(n => n.Location).ToArray();
            var canvas = window.FindControl<NodifyEditor>("Editor")!;
            try
            {
                for (var pass = 0; pass < 2; pass++)
                {
                    using var snapshot = ScenarioDraft.Copy(graph);
                    window.LoadPreview(snapshot, arrange: false);
                    if (pass == 0) window.Show();
                    Dispatcher.UIThread.RunJobs();
                    window.UpdateLayout();
                    CollectionAssert.AreEqual(positions, snapshot.Nodes.Select(n => n.Location).ToArray());
                    Assert.IsFalse(editor.IsModified);
                    var views = canvas.GetVisualDescendants().OfType<BaseNode>().ToArray();
                    Assert.HasCount(3, views);
                    var bottom = views.Where(v => v.Location.Y == 100).Max(v => v.Location.Y + v.Bounds.Height);
                    var line = canvas.GetVisualDescendants().OfType<ScenarioConnection>().Single();
                    var pen = new Avalonia.Media.Pen(Avalonia.Media.Brushes.Black, 4);
                    Assert.IsTrue(Enumerable.Range(8, 35).Any(d => line.DefiningGeometry!.StrokeContains(pen,
                        new Point(500, (bottom + 900) / 2 + d))));
                    if (pass == 0)
                    {
                        var viewport = (Control)canvas.Parent!;
                        foreach (var view in views)
                        {
                            var origin = view.TranslatePoint(default, viewport)!.Value;
                            Assert.IsTrue(new Rect(viewport.Bounds.Size).Contains(new Rect(origin, view.Bounds.Size * canvas.Zoom)));
                        }
                        canvas.Zoom = 0.75;
                    }
                    else Assert.AreEqual(0.75, canvas.Zoom);
                }
            }
            finally
            {
                window.Close();
                WeakReferenceMessenger.Default.UnregisterAll(editor);
            }
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public async Task AutoArrange_Click_PreservesGraphAndRoutesBranchesInPortOrder()
    {
        await HeadlessTest.RunAsync(() =>
        {
            var previous = ServiceManager.Services;
            using var services = new ServiceCollection().BuildServiceProvider();
            var editor = new TaskEditorViewModel();
            var window = new TaskEditor { WindowState = WindowState.Normal, Width = 1080, Height = 720, DataContext = editor };
            try
            {
                var graph = editor.Graph;
                var start = (ScenarioMethodNode)graph.Nodes[0];
                var split = new ScenarioMethod(ScenarioMethodType.OneToTwo).GenerateNode();
                var upper = new ScenarioMethod(ScenarioMethodType.Condition).GenerateNode();
                var lower = new ScenarioMethod(ScenarioMethodType.OneToTwo).GenerateNode();
                graph.Nodes.Add(lower);
                graph.Nodes.Add(split);
                graph.Nodes.Add(upper);
                editor.Connect(start.Output[0], split.Input[0], false);
                editor.Connect(split.Output[1], lower.Input[0], false);
                editor.Connect(split.Output[0], upper.Input[0], false);
                editor.SplitConnection(graph.Connections.First(), default);
                var knot = (KnotNodeViewModel)graph.Nodes.Last();
                var edges = graph.Connections.ToArray();
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var button = window.FindControl<Button>("ArrangeNodesButton")!;
                var canvas = window.FindControl<NodifyEditor>("Editor")!;
                var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
                void Arrange()
                {
                    editor.IsModified = false;
                    window.MouseMove(point);
                    window.MouseDown(point, MouseButton.Left);
                    window.MouseUp(point, MouseButton.Left);
                    Dispatcher.UIThread.RunJobs();
                }
                Arrange();
                Assert.IsTrue(editor.IsModified);
                Assert.IsTrue(start.Location.X < knot.Location.X && knot.Location.X < split.Location.X);
                Assert.IsTrue(split.Location.X < upper.Location.X && upper.Location.X == lower.Location.X);
                Assert.IsTrue(upper.Location.Y < lower.Location.Y);
                Assert.IsTrue(graph.Nodes[1].Location.Y > lower.Location.Y);
                CollectionAssert.AreEqual(edges, graph.Connections.ToArray());
                var views = canvas.GetVisualDescendants().OfType<BaseNode>().ToArray();
                Assert.AreEqual(graph.Nodes.Count, views.Length);
                foreach (var view in views)
                {
                    var node = (ScenarioNodeBase)view.DataContext!;
                    Assert.AreEqual(node.Location, view.Location);
                    var bounds = new Rect(view.Location, view.Bounds.Size);
                    Assert.IsFalse(views.Any(other => other != view && bounds.Intersects(new Rect(other.Location, other.Bounds.Size))));
                }
                Assert.IsTrue(split.Output[0].Anchor.X > split.Location.X);
                Assert.IsTrue(upper.Input[0].Anchor.X > split.Output[0].Anchor.X);
                var positions = graph.Nodes.Select(n => n.Location).ToArray();
                Arrange();
                Assert.IsFalse(editor.IsModified);
                CollectionAssert.AreEqual(positions, graph.Nodes.Select(n => n.Location).ToArray());
                ServiceManager.Services = services;
                var json = JsonSerializer.Serialize(graph, ConfigManger.DefaultOptions);
                using var restored = JsonSerializer.Deserialize<Kitopia.Desktop.Features.CustomScenario.CustomScenario>(json, ConfigManger.DefaultOptions)!;
                CollectionAssert.AreEqual(positions, restored.Nodes.Select(n => n.Location).ToArray());
            }
            finally
            {
                ServiceManager.Services = previous;
                editor.IsModified = false;
                window.Close();
                WeakReferenceMessenger.Default.UnregisterAll(editor);
                editor.Scenario.Dispose();
            }
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public async Task NodePicker_RightArrowThenEnter_ConnectsDisplayedParameter()
    {
        await HeadlessTest.RunAsync(() =>
        {
            var previous = ScenarioMethodCategoryGroup.RootScenarioMethodCategoryGroup;
            var editor = new TaskEditorViewModel();
            var source = new ConnectorItem
            {
                Source = (ScenarioMethodNode)editor.Graph.Nodes[0], ConnectorType = ConnectorType.Output,
                Title = "Text", InputObject = new CustomScenarioValue(typeof(string), "")
            };
            var node = new ScenarioMethodNode { Title = "Replace", ScenarioMethod = new ScenarioMethod(ScenarioMethodType.Default) };
            foreach (var name in new[] { "Original", "Replacement" })
                node.Input.Add(new ConnectorItem { Source = node, Title = name, InputObject = new CustomScenarioValue(typeof(string), "") });
            var window = new TaskNodeSearchWindow();
            try
            {
                var first = (ScenarioMethodNode)node.Copy();
                first.Title = "Append";
                ScenarioMethodCategoryGroup.RootScenarioMethodCategoryGroup = new ScenarioMethodCategoryGroup
                {
                    Name = "Text", Methods = { ["replace"] = node, ["append"] = first }
                };
                var picker = new TaskNodeSearchViewModel(source, editor, default);
                window.DataContext = picker;
                window.Show();
                Dispatcher.UIThread.RunJobs();
                Assert.AreSame(first, picker.SelectedNode!.Node);
                var choose = window.GetVisualDescendants().OfType<Button>().Single(b =>
                    b.DataContext is NodeSearchItemViewModel item && item.Node == node && Equals(b.Content, "…"));
                var point = choose.TranslatePoint(new Point(choose.Bounds.Width / 2, choose.Bounds.Height / 2), window)!.Value;
                window.MouseMove(point);
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(window.IsVisible);
                Assert.IsEmpty(editor.Graph.Connections);
                Assert.AreSame(node.Input[0], picker.SelectedNode!.Port);
                window.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, null);
                Dispatcher.UIThread.RunJobs();
                Assert.AreSame(node.Input[1], picker.SelectedNode.Port);
                Assert.IsTrue(window.GetVisualDescendants().OfType<TextBlock>().Any(t =>
                    t.IsEffectivelyVisible && t.Text == picker.SelectedNode.PortLabel && t.Bounds.Height > 0));
                window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual("Replacement", editor.Graph.Connections.Single().Target.Title);
                Assert.IsFalse(window.IsVisible);
            }
            finally
            {
                ScenarioMethodCategoryGroup.RootScenarioMethodCategoryGroup = previous;
                if (window.IsVisible) window.Close();
                WeakReferenceMessenger.Default.UnregisterAll(editor);
                editor.Scenario.Dispose();
            }
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public async Task NodePicker_KeyboardAndPointer_ExpandFilterAndInsertAtDropPoint()
    {
        await HeadlessTest.RunAsync(() =>
        {
            var editor = new TaskEditorViewModel();
            var location = new Point(127, 261);
            var picker = new TaskNodeSearchViewModel(null, editor, location);
            var window = new TaskNodeSearchWindow { DataContext = picker };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var list = window.FindControl<ListBox>("Results")!;
                var search = window.FindControl<TextBox>("SearchBox")!;
                Assert.IsTrue(search.IsFocused);
                var group = (NodeSearchGroup)list.SelectedItem!;
                window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(group.Expanded);
                window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
                Dispatcher.UIThread.RunJobs();
                Assert.AreSame(group.Items[0], picker.SelectedNode);
                search.Text = "no-such-node-7254";
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(0, list.ItemCount);
                search.Text = group.Items[0].DisplayName;
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(0, list.SelectedIndex);
                var first = list.ContainerFromIndex(0)!;
                var point = first.TranslatePoint(new Point(30, first.Bounds.Height / 2), window)!.Value;
                var count = editor.Graph.Nodes.Count;
                window.MouseMove(point);
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(count + 1, editor.Graph.Nodes.Count);
                Assert.AreEqual(location, editor.Graph.Nodes.Last().Location);
                Assert.IsFalse(window.IsVisible);
            }
            finally
            {
                if (window.IsVisible) window.Close();
                WeakReferenceMessenger.Default.UnregisterAll(editor);
                editor.Scenario.Dispose();
            }
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public async Task NodeLibrary_LargeCategory_RealizesOnlyViewportWhenExpandedAndScrolled()
    {
        await HeadlessTest.RunAsync(() =>
        {
            var root = ScenarioMethodCategoryGroup.RootScenarioMethodCategoryGroup;
            var group = new ScenarioMethodCategoryGroup { Name = "Large category" };
            for (var i = 0; i < 200; i++)
                group.Methods.Add(i.ToString(), new ScenarioMethodNode
                {
                    ScenarioMethod = new ScenarioMethod(ScenarioMethodType.Default), Title = $"Item {i}"
                });
            var model = new TaskEditorViewModel();
            var window = new TaskEditor { WindowState = WindowState.Normal, Width = 960, Height = 600 };
            root.Childrens.Add(group.Name, group);
            try
            {
                window.DataContext = model;
                var sidebar = window.FindControl<Border>("Border")!;
                ((TabControl)sidebar.Child!).SelectedIndex = 2;
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var scroll = sidebar.GetVisualDescendants().OfType<ScrollViewer>()
                    .Single(s => s.Classes.Contains("kitopia-node-palette"));
                var category = scroll.GetVisualDescendants().OfType<Expander>().Single(e => Equals(e.Header, group.Name));
                Node[] Nodes() => category.GetVisualDescendants().OfType<Node>().Where(n => n.IsEffectivelyVisible).ToArray();
                Assert.IsEmpty(Nodes());
                category.BringIntoView();
                Dispatcher.UIThread.RunJobs();
                category.IsExpanded = true;
                Dispatcher.UIThread.RunJobs();
                var first = Nodes();
                Assert.IsTrue(first.Length is > 0 and < 40, $"Expanded {first.Length}");
                Assert.IsTrue(first.Any(n => n.DataContext == group.Methods.Values.First()));
                scroll.ScrollToEnd();
                Dispatcher.UIThread.RunJobs();
                var last = Nodes();
                Assert.IsTrue(last.Length is > 0 and < 40, $"Scrolled {last.Length}");
                Assert.IsTrue(last.Any(n => n.DataContext == group.Methods.Values.Last()));
                Assert.IsFalse(last.Any(n => n.DataContext == group.Methods.Values.First()));
            }
            finally
            {
                root.Childrens.Remove(group.Name);
                model.IsModified = false;
                window.Close();
                WeakReferenceMessenger.Default.UnregisterAll(model);
                model.Scenario.Dispose();
            }
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public async Task BigIntegerEditor_StoresExactValuesAndRejectsInvalidInput()
    {
        await HeadlessTest.RunAsync(() =>
        {
            var model = new TaskEditorViewModel();
            var window = new TaskEditor { DataContext = model, Width = 1280, Height = 800 };
            try
            {
                var node = new ScenarioCatalog(null, model.Scenario).Create("constant:BigInteger");
                node.Location = new Point(320, 50);
                model.Scenario.Nodes.Add(node);
                var input = node.Input.Single();
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var field = window.FindControl<NodifyEditor>("Editor")!.GetVisualDescendants().OfType<TextBox>()
                    .Single(t => t.DataContext == input);
                Assert.AreEqual("0", field.Text);
                const string literal = "-1234567890123456789012345678901234567890";
                field.Text = literal;
                Assert.AreEqual(System.Numerics.BigInteger.Parse(literal), input.RuntimeValue);
                field.Text = "1.25";
                Assert.IsTrue(input.IsMissingInput(null, []));
                field.Text = "12";
                Assert.AreEqual(new System.Numerics.BigInteger(12), input.RuntimeValue);
            }
            finally
            {
                model.IsModified = false;
                window.Close();
                WeakReferenceMessenger.Default.UnregisterAll(model);
                model.Scenario.Dispose();
            }
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public async Task PathPicker_LanguageBinding_FollowsVisualLifetime()
    {
        await HeadlessTest.RunAsync(() =>
        {
            using var graph = ScenarioGraphEditing.Create();
            var input = new ScenarioCatalog(null, graph).Create("constant:directory").Input.Single();
            var editor = (Grid)new NodeInputDataTemplateSelector().Build(input)!;
            var window = new Window { Content = editor, DataContext = input };
            var previous = Lang.Current.Language;
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var button = editor.Children.OfType<Button>().Single();
                var path = editor.Children.OfType<TextBox>().Single();
                Lang.Current.UseLanguage(previous == "en-US" ? "zh-CN" : "en-US");
                Assert.AreEqual(Lang.Get("lang.kitopia.select_folder"), button.Content);
                Assert.AreEqual(Lang.Get("lang.kitopia.nodes.enter_path"), path.PlaceholderText);
                window.Content = null;
                Dispatcher.UIThread.RunJobs();
                var label = button.Content;
                var hint = path.PlaceholderText;
                Lang.Current.UseLanguage(previous);
                Assert.AreEqual(label, button.Content);
                Assert.AreEqual(hint, path.PlaceholderText);
                window.Content = editor;
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(Lang.Get("lang.kitopia.select_folder"), button.Content);
                Assert.AreEqual(Lang.Get("lang.kitopia.nodes.enter_path"), path.PlaceholderText);
            }
            finally
            {
                window.Close();
                Lang.Current.UseLanguage(previous);
            }
        });
    }

    [TestMethod]
    public async Task Canvas_FixedPaths_BrowseButtonsMatchPortsAndFileListCanBeCleared()
    {
        await HeadlessTest.RunAsync(async () =>
        {
            using var services = new ServiceCollection().BuildServiceProvider();
            var model = new TaskEditorViewModel();
            var window = new TaskEditor { DataContext = model, Width = 1280, Height = 800 };
            try
            {
                var catalog = new TaskNodeSearchViewModel(null, model, default);
                var paths = new Dictionary<string, ConnectorItem>();
                foreach (var binding in new[] { "filePath", "directory", "outputPath", "files" })
                {
                    var entry = catalog.FilteredNodes.Single(item => item.Node.ScenarioMethod is { Type: ScenarioMethodType.Default } &&
                        item.Node.Input.Single().BindingName == binding);
                    catalog.ConfirmSelect(entry);
                    var node = (ScenarioMethodNode)model.Scenario.Nodes.Last();
                    node.Location = new Point(320, paths.Count * 145 + 30);
                    paths.Add(binding, node.Input.Single());
                }
                var method = typeof(FileNodes).GetMethod(nameof(FileNodes.Copy))!;
                var copy = new ScenarioMethod(method, new PluginLocalInfo(), method.GetCustomAttribute<ScenarioMethodAttribute>()!,
                    ScenarioMethodType.PluginMethod, services).GenerateNode();
                copy.Location = new Point(730, 50);
                model.Scenario.Nodes.Add(copy);
                paths.Add("source", copy.Input[1]);
                paths.Add("destination", copy.Input[2]);
                var extract = typeof(FileLifecycleNodes).GetMethod(nameof(FileLifecycleNodes.ExtractZip))!;
                var zip = new ScenarioMethod(extract, new PluginLocalInfo(), extract.GetCustomAttribute<ScenarioMethodAttribute>()!,
                    ScenarioMethodType.PluginMethod, services).GenerateNode();
                zip.Location = new Point(730, 300);
                model.Scenario.Nodes.Add(zip);
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var canvas = window.FindControl<NodifyEditor>("Editor")!;
                var buttons = canvas.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).ToArray();
                var newDirectory = zip.Input.Single(input => input.BindingName == "directory");
                Assert.IsFalse(buttons.Any(b => b.DataContext == newDirectory));
                Assert.AreEqual(Lang.Get("lang.kitopia.nodes.enter_new_directory"),
                    canvas.GetVisualDescendants().OfType<TextBox>().Single(t => t.DataContext == newDirectory).PlaceholderText);
                foreach (var (binding, input) in paths.Where(pair => pair.Key != "files"))
                {
                    var browse = buttons.Single(b => b.DataContext == input && b.Content is string);
                    var label = binding switch
                    {
                        "directory" => "lang.kitopia.select_folder",
                        "outputPath" or "destination" => "lang.kitopia.nodes.choose_save_path",
                        _ => "lang.kitopia.select_file"
                    };
                    Assert.AreEqual(Lang.Get(label), browse.Content, binding);
                    Assert.IsTrue(browse.Bounds.Width > 30, $"{binding}: {browse.Bounds}");
                    Assert.IsTrue(browse.GetVisualDescendants().OfType<TextBlock>().Any(t =>
                        t.Text == Lang.Get(label) && t.IsEffectivelyVisible && t.Bounds.Width > 0), binding);
                    var field = canvas.GetVisualDescendants().OfType<TextBox>().Single(t => t.DataContext == input);
                    Assert.AreEqual(Lang.Get("lang.kitopia.nodes.enter_path"), field.PlaceholderText, binding);
                    input.InputObject.Value = @"C:\Example\A long folder name\file.txt";
                    Dispatcher.UIThread.RunJobs();
                    Assert.AreEqual(input.InputObject.Value, field.Text);
                    Assert.AreEqual(field.Text, ToolTip.GetTip(field));
                }
                var list = paths["files"];
                var select = buttons.Single(b => b.DataContext == list && Equals(b.Content, Lang.Get("lang.kitopia.nodes.select_files")));
                list.InputObject.Value = new[] { "z.txt", "a.txt" };
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(Lang.Format("lang.kitopia.nodes.selected_files", 2), select.Content);
                Assert.AreEqual($"z.txt{Environment.NewLine}a.txt", ToolTip.GetTip(select));
                var clear = buttons.Single(b => b.DataContext == list && Equals(b.Content, Lang.Get("lang.kitopia.clear")));
                var point = clear.TranslatePoint(new Point(clear.Bounds.Width / 2, clear.Bounds.Height / 2), window)!.Value;
                window.MouseMove(point);
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                Assert.IsEmpty((IReadOnlyList<string>)list.InputObject.Value!);
                Assert.IsNull(model.PendingConnection.Source);
                var interaction = new InteractionNodes();
                var cancelled = new CancellationToken(true);
                await Assert.ThrowsAsync<OperationCanceledException>(() => interaction.PickFile(cancelled));
                await Assert.ThrowsAsync<OperationCanceledException>(() => interaction.PickSavePath("test.txt", cancelled));
                return true;
            }
            finally
            {
                model.IsModified = false;
                window.Close();
                WeakReferenceMessenger.Default.UnregisterAll(model);
                model.Scenario.Dispose();
            }
        });
    }

    [TestMethod]
    public async Task Canvas_CompressPictureFormat_ClickSelectsFormatAndOnlyPortStartsConnection()
    {
        await HeadlessTest.RunAsync(() =>
        {
            using var services = new ServiceCollection().BuildServiceProvider();
            var model = new TaskEditorViewModel();
            var window = new TaskEditor { DataContext = model, Width = 1280, Height = 800 };
            try
            {
                var method = typeof(FfmpegNodes).GetMethod(nameof(FfmpegNodes.CompressPicture))!;
                var plugin = new PluginLocalInfo { PluginBaseInfo = new PluginBaseInfo { NameSign = "kitopiaex" } };
                var node = new ScenarioMethod(method, plugin, method.GetCustomAttribute<ScenarioMethodAttribute>()!,
                    ScenarioMethodType.PluginMethod, services).GenerateNode();
                node.Location = new Avalonia.Point(80, 40);
                model.Graph.Nodes.Add(node);
                var format = node.Input.Single(port => port.BindingName == "format");
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var canvas = window.FindControl<NodifyEditor>("Editor")!;
                var combo = canvas.GetVisualDescendants().OfType<ComboBox>().Single(c => c.DataContext == format);
                Assert.AreEqual(ImageCompressionFormat.WebP, combo.SelectedItem);
                var arrow = combo.TranslatePoint(new Avalonia.Point(combo.Bounds.Width - 12, combo.Bounds.Height / 2), window)!.Value;
                window.MouseMove(arrow);
                window.MouseDown(arrow, MouseButton.Left);
                window.MouseUp(arrow, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                Assert.IsNull(model.PendingConnection.Source);
                Assert.IsTrue(combo.IsDropDownOpen);

                var png = combo.ContainerFromItem(ImageCompressionFormat.PNG)!;
                var popup = TopLevel.GetTopLevel(png)!;
                var option = png.TranslatePoint(new Avalonia.Point(png.Bounds.Width / 2, png.Bounds.Height / 2), popup)!.Value;
                popup.MouseMove(option);
                popup.MouseDown(option, MouseButton.Left);
                popup.MouseUp(option, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                Assert.IsFalse(combo.IsDropDownOpen);
                Assert.AreEqual(ImageCompressionFormat.PNG, format.InputObject.Value);
                Assert.IsNull(model.PendingConnection.Source);

                var port = canvas.GetVisualDescendants().OfType<NodeInput>().Single(p => p.DataContext == format);
                var thumb = port.GetVisualDescendants().OfType<Control>().Single(c => c.Name == "PART_Connector");
                var point = thumb.TranslatePoint(new Avalonia.Point(thumb.Bounds.Width / 2, thumb.Bounds.Height / 2), window)!.Value;
                window.MouseMove(point);
                window.MouseDown(point, MouseButton.Left);
                window.MouseMove(point.WithX(point.X - 12), RawInputModifiers.LeftMouseButton);
                Assert.AreSame(format, model.PendingConnection.Source);
                window.MouseUp(point, MouseButton.Left);
            }
            finally
            {
                model.IsModified = false;
                window.Close();
                WeakReferenceMessenger.Default.UnregisterAll(model);
                model.Scenario.Dispose();
            }
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public async Task Canvas_TriggerContextFollowsDraftRulesAndKeepsWiredOutputs()
    {
        await HeadlessTest.RunAsync(() =>
        {
            var model = new TaskEditorViewModel();
            var window = new TaskEditor { DataContext = model, Width = 1100, Height = 800 };
            try
            {
                var context = new ScenarioMethod(ScenarioMethodType.TriggerContext).GenerateNode();
                var concat = new ScenarioMethod(ScenarioMethodType.Concat).GenerateNode();
                model.Graph.Nodes.Add(context);
                model.Graph.Nodes.Add(concat);
                var path = context.Output.Single(p => p.BindingName == "path");
                var canvas = window.FindControl<NodifyEditor>("Editor")!;
                window.Show();
                void Check(params string[] extra)
                {
                    Dispatcher.UIThread.RunJobs();
                    var visible = canvas.GetVisualDescendants().OfType<NodeOutput>()
                        .Where(p => p.IsEffectivelyVisible && p.DataContext is ConnectorItem item && item.Source == context)
                        .Select(p => ((ConnectorItem)p.DataContext!).BindingName).ToArray();
                    CollectionAssert.AreEquivalent(new[] { "flow", "triggerKind", "time" }.Concat(extra).ToArray(), visible);
                }

                Check();
                model.AddExternalTriggerCommand.Execute(null);
                var rule = model.ExternalTriggers.Single();
                Check("path", "directory", "change");
                rule.Kind = ExternalTriggerRuleViewModel.TriggerKind.Directory;
                model.Connect(path, concat.Input[2]);
                rule.Kind = ExternalTriggerRuleViewModel.TriggerKind.Process;
                Check("path", "processName", "pid", "executable");
                var search = new TaskNodeSearchViewModel(concat.Input[3], model, default);
                var result = search.FilteredNodes.Single(n => n.Node.ScenarioMethod is { Type: ScenarioMethodType.TriggerContext });
                Assert.IsTrue(result.Ports.Any(p => p.BindingName == "processName"));
                Assert.IsFalse(result.Ports.Any(p => p.BindingName == "path"));
                model.AddScheduleCommand.Execute(null);
                Check("path", "processName", "pid", "executable", "scheduledTime");
                model.SchedulesEnabled = false;
                model.RemoveExternalTriggerCommand.Execute(rule);
                Check("path");
                Assert.AreSame(path, model.Graph.Connections.Single().Source);
                model.DisconnectConnectorCommand.Execute(path);
                Check();
                model.Scenario.RunHotKey = new HotKeyModel { IsEnabled = true };
                Check("window", "x", "y");
                model.Scenario.RunHotKey.IsEnabled = false;
                Check();
                model.SchedulesEnabled = true;
                Check("scheduledTime");
                model.RemoveScheduleCommand.Execute(model.Schedules.Single());
                Check();

                // Reopen a configured graph: use its rules, not the previous editor state.
                model.Scenario.AutoTriggers = ["process:notepad", "directory:" + Path.GetTempPath(), "interval:1:0"];
                model.Scenario.SchedulesEnabled = false;
                model.Load(model.Scenario);
                Check("path", "directory", "change", "processName", "pid", "executable");
                model.SchedulesEnabled = true;
                Check("path", "directory", "change", "processName", "pid", "executable", "scheduledTime");
                Assert.AreEqual(13, context.Output.Count);
            }
            finally
            {
                model.IsModified = false;
                window.Close();
                WeakReferenceMessenger.Default.UnregisterAll(model);
                model.Scenario.Dispose();
            }
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public async Task Canvas_ConnectedEditorsRestoreValuesAndAdvancedOutputsStayVisibleWhenWired()
    {
        await HeadlessTest.RunAsync(() =>
        {
            var model = new TaskEditorViewModel();
            var window = new TaskEditor { DataContext = model, Width = 1100, Height = 800 };
            try
            {
                model.ActionSurfaceOptions.Single(option => option.Surface == ActionSurface.ScreenCapture).IsSelected = true;
                var start = (ScenarioMethodNode)model.Scenario.Nodes[0];
                var advanced = start.Output.Single(port => port.InputObject.SerializeType == typeof(nint));
                var library = new TaskNodeSearchViewModel(null, model, default);
                var integer = library.FilteredNodes.Single(item => item.Node.ScenarioMethod is { Type: ScenarioMethodType.Default } &&
                    item.Node.Output.Single().InputObject.SerializeType == typeof(int));
                library.ConfirmSelect(integer);
                var source = (ScenarioMethodNode)model.Scenario.Nodes.Last();
                library.ConfirmSelect(integer);
                var target = (ScenarioMethodNode)model.Scenario.Nodes.Last();
                var input = target.Input.Single();
                input.InputObject.Value = 42;
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var canvas = window.FindControl<NodifyEditor>("Editor")!;
                var port = canvas.GetVisualDescendants().OfType<NodeInput>().Single(p => p.DataContext == input);
                var editor = port.GetVisualDescendants().OfType<Ursa.Controls.NumericIntUpDown>().Single();
                Assert.IsTrue(editor.IsEffectivelyVisible);
                model.Connect(source.Output.Single(), input);
                Dispatcher.UIThread.RunJobs();
                Assert.IsFalse(editor.IsEffectivelyVisible);
                Assert.IsTrue(port.IsEffectivelyVisible);
                model.DisconnectConnectorCommand.Execute(input);
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(editor.IsEffectivelyVisible);
                Assert.AreEqual(42, input.InputObject.Value);
                bool Visible() => canvas.GetVisualDescendants().OfType<NodeOutput>()
                    .Any(p => p.DataContext == advanced && p.IsEffectivelyVisible);
                Assert.IsFalse(Visible());
                start.ShowAdvanced = true;
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(Visible());
                var equal = new ScenarioMethod(ScenarioMethodType.Equal).GenerateNode();
                model.Scenario.Nodes.Add(equal);
                model.Connect(advanced, equal.Input[1]);
                start.ShowAdvanced = false;
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(Visible());
                model.DisconnectConnectorCommand.Execute(advanced);
                Dispatcher.UIThread.RunJobs();
                Assert.IsFalse(Visible());
            }
            finally
            {
                model.IsModified = false;
                window.Close();
                WeakReferenceMessenger.Default.UnregisterAll(model);
                model.Scenario.Dispose();
            }
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public async Task Variables_NarrowSidebar_ShowsFullWidthInputsAndBothVariableActions()
    {
        await HeadlessTest.RunAsync(() =>
        {
            var previous = Lang.Current.Language;
            var application = Application.Current!;
            var previousTheme = application.RequestedThemeVariant;
            var model = new TaskEditorViewModel();
            var window = new TaskEditor
            {
                WindowState = WindowState.Normal, Width = 960, Height = 800,
                DataContext = model
            };
            try
            {
                model.ActionSurfaceOptions.Single(option => option.Surface == ActionSurface.ScreenCapture).IsSelected = true;
                var start = (ScenarioMethodNode)model.Scenario.Nodes[0];
                Assert.AreEqual(typeof(ScreenCaptureResult), start.Output.Single(port => port.BindingName != null).InputObject.SerializeType);
                Assert.IsEmpty(model.ManualInputs);
                model.InputValues.Add("manual", new CustomScenarioValue(typeof(ScreenCaptureResult), null!));
                Assert.AreEqual("manual", model.ManualInputs.Single().Key);
                model.Scenario.Values.Add("long_variable_name_for_layout", new CustomScenarioValue(typeof(string), null!));
                model.Scenario.TempValue.Add("counter", new CustomScenarioValue(typeof(object), null!));
                var sidebar = window.FindControl<Border>("Border")!;
                var column = ((Grid)sidebar.Parent!).ColumnDefinitions[0];
                column.Width = new GridLength(column.MinWidth);
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var canvas = window.FindControl<NodifyEditor>("Editor")!;
                var run = window.GetVisualDescendants().OfType<Button>().Single(b => b.Command == model.VerifyNodeCommand);
                var tabs = (TabControl)sidebar.Child!;
                foreach (var (language, theme) in new[] { ("zh-CN", ThemeVariant.Light), ("en-US", ThemeVariant.Dark) })
                {
                    Lang.Current.UseLanguage(language);
                    application.RequestedThemeVariant = theme;
                    foreach (var index in new[] { 0, 1 })
                    {
                        tabs.SelectedIndex = index;
                        Dispatcher.UIThread.RunJobs();
                        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    }

                    Assert.AreEqual(theme, window.ActualThemeVariant);
                    var actions = sidebar.GetVisualDescendants().OfType<TaskEditorValueToScenarioMethodNode>()
                        .Where(action => action.IsEffectivelyVisible)
                        .Select(action =>
                        {
                            var methodNode = action.Node as ScenarioMethodNode;
                            Assert.IsNotNull(methodNode);
                            Assert.IsNotNull(methodNode.ScenarioMethod);
                            return (Action: action, methodNode.ScenarioMethod.Type);
                        }).ToArray();
                    CollectionAssert.AreEquivalent(new[]
                    {
                        ScenarioMethodType.InputVariableGet,
                        ScenarioMethodType.VariableGet, ScenarioMethodType.VariableSet,
                        ScenarioMethodType.TempVariableGet, ScenarioMethodType.TempVariableSet
                    }, actions.Select(a => a.Type).ToArray());
                    foreach (var (action, type) in actions)
                    {
                        var node = action.GetVisualDescendants().OfType<Node>().Single();
                        Assert.AreSame(action.Node, node.DataContext);
                        var set = type is ScenarioMethodType.VariableSet or ScenarioMethodType.TempVariableSet;
                        var label = node.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("value-action"));
                        Assert.AreEqual(Lang.Get(set ? "lang.kitopia.editor.set" : "lang.kitopia.get"), label.Text);
                        Assert.IsTrue(label.Bounds.Width > 0 && label.Bounds.Width < node.Bounds.Width);
                        if (type == ScenarioMethodType.InputVariableGet)
                            Assert.IsTrue(node.Bounds.Width > sidebar.Bounds.Width * 0.75);
                    }

                    var details = run.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("toolbar-detail"));
                    Assert.IsTrue(details.IsEffectivelyVisible);
                    column.Width = new GridLength(column.MaxWidth);
                    Dispatcher.UIThread.RunJobs();
                    Assert.IsFalse(details.IsEffectivelyVisible);
                    var saveAndExitDetails = window.GetVisualDescendants().OfType<Button>()
                        .Single(b => b.Command == model.SaveAndQuitCustomScenarioCommand)
                        .GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("toolbar-detail"));
                    Assert.IsFalse(saveAndExitDetails.IsEffectivelyVisible);
                    var bottomRight = run.TranslatePoint(new Point(run.Bounds.Width, run.Bounds.Height), canvas)!.Value;
                    Assert.IsTrue(bottomRight.Y <= 0 && bottomRight.X <= canvas.Bounds.Width);
                    column.Width = new GridLength(column.MinWidth);
                }
            }
            finally
            {
                model.IsModified = false;
                window.Close();
                WeakReferenceMessenger.Default.UnregisterAll(model);
                model.Scenario.Dispose();
                Lang.Current.UseLanguage(previous);
                application.RequestedThemeVariant = previousTheme;
            }
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public async Task TaskEditor_NodeViewsAndCanvas_CollapseEmptyFooterUseShowTemplateInLibraryAndCompactSearchItem()
    {
        await HeadlessTest.RunAsync(() =>
        {
            var model = new TaskEditorViewModel();
            var window = new TaskEditor { WindowState = WindowState.Normal, Width = 1280, Height = 800, DataContext = model };
            try
            {
                var catalog = new TaskNodeSearchViewModel(null, model, default);
                var stringEntry = catalog.FilteredNodes.First(item =>
                    item.Node.ScenarioMethod is { Type: ScenarioMethodType.Default } &&
                    item.Node.Input.Count == 1 &&
                    item.Node.Input[0].InputObject.ShowType == typeof(string) &&
                    !item.Node.Input[0].OnlySelfInput);
                catalog.ConfirmSelect(stringEntry);
                var plainNode = (ScenarioMethodNode)model.Graph.Nodes.Last();
                plainNode.Location = new Point(320, 40);

                var searchEntry = catalog.FilteredNodes.First(item =>
                    item.Node.ScenarioMethod is { Type: ScenarioMethodType.OpenRunLocalProject });
                catalog.ConfirmSelect(searchEntry);
                var searchNode = (ScenarioMethodNode)model.Graph.Nodes.Last();
                searchNode.Location = new Point(320, 220);

                var sidebar = window.FindControl<Border>("Border")!;
                var tabs = (TabControl)sidebar.Child!;
                tabs.SelectedIndex = 2;
                window.Show();
                Dispatcher.UIThread.RunJobs();

                var scroll = sidebar.GetVisualDescendants().OfType<ScrollViewer>()
                    .Single(s => s.Classes.Contains("kitopia-node-palette"));
                var firstCategory = scroll.GetVisualDescendants().OfType<Expander>().First();
                firstCategory.IsExpanded = true;
                Dispatcher.UIThread.RunJobs();

                var libraryNodes = firstCategory.GetVisualDescendants().OfType<Node>()
                    .Where(n => n.IsEffectivelyVisible).ToArray();
                Assert.IsTrue(libraryNodes.Length > 0);
                foreach (var viewNode in libraryNodes)
                {
                    Assert.IsTrue(viewNode.Classes.Contains("View"));
                    Assert.IsEmpty(viewNode.GetVisualDescendants().OfType<TextBox>().ToArray());
                    Assert.IsEmpty(viewNode.GetVisualDescendants().OfType<ComboBox>().ToArray());
                    Assert.IsEmpty(viewNode.GetVisualDescendants().OfType<ToggleSwitch>().ToArray());
                }

                var canvas = window.FindControl<NodifyEditor>("Editor")!;
                var plainView = canvas.GetVisualDescendants().OfType<Node>().Single(n => n.DataContext == plainNode);
                var footerBorder = plainView.GetVisualDescendants().OfType<Border>()
                    .Single(b => b.Name == "NodeFooterBorder");
                Assert.IsFalse(footerBorder.IsEffectivelyVisible);
                Assert.AreEqual(0d, footerBorder.Bounds.Height);

                var searchView = canvas.GetVisualDescendants().OfType<Node>().Single(n => n.DataContext == searchNode);
                var searchPicker = searchView.GetVisualDescendants().OfType<Kitopia.Desktop.Controls.SearchItemShow>().Single();
                Assert.IsTrue(searchPicker.Classes.Contains("compact"));
                Assert.IsTrue(searchPicker.Bounds.Height <= 32d);
            }
            finally
            {
                model.IsModified = false;
                window.Close();
                WeakReferenceMessenger.Default.UnregisterAll(model);
                model.Scenario.Dispose();
            }
            return Task.CompletedTask;
        });
    }
}
