#region

using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Kitopia.Feature.Localization;
using Kitopia.Desktop.Features.Search;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.Services.Plugin;
using Kitopia.Desktop.Features.Utils;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.CustomScenario;
using PluginCore.Notifications;
using PluginCore.SearchWindow.InputData;
using ScenarioModel = Kitopia.Desktop.Features.CustomScenario.CustomScenario;

#endregion

namespace Kitopia.Desktop.Features.CustomScenario.ViewModels.TaskEditor;

public partial class TaskEditorViewModel : ObservableRecipient
{
    private const string DragDataMarker = "KitopiaPointItem";
    private bool _isApplyingEntryInputs;
    internal List<string> RecentNodeKeys { get; } = [];

    public static object? CurrentDragPayload { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCustomScenarioCommand))]
    [NotifyCanExecuteChangedFor(nameof(SaveAndQuitCustomScenarioCommand))]
    private bool _isModified;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(Graph))]
    private ScenarioModel _scenario = ScenarioGraphEditing.Create();
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanEdit))] private bool _isPreview;
    private ScenarioDebugger? _debugger;
    public bool IsDebugging => _debugger != null;
    public bool CanEdit => !IsPreview && !IsDebugging;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsDebugPaused), nameof(CanInspectResult))]
    private ScenarioNodeBase? _debugNode;
    [ObservableProperty] private bool _showDebugText;
    [ObservableProperty] private int _debugFrame = -1;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasDebugCallers))] private string[] _debugFrames = [];
    public bool HasDebugCallers => DebugFrames.Length > 1;
    [ObservableProperty] private ScenarioInspection? _debugWatch;
    public bool IsDebugPaused => DebugNode != null;
    public bool CanInspectResult => IsDebugPaused && DebugFrame == 0 && _debugger is { IsResult: false };
    public ScenarioNodeBase[] Breakpoints => Graph.Nodes.Where(n => n.HasBreakpoint).ToArray();

    partial void OnDebugNodeChanged(ScenarioNodeBase? oldValue, ScenarioNodeBase? newValue)
    {
        if (oldValue != null) oldValue.IsDebugCurrent = false;
        if (newValue != null) newValue.IsDebugCurrent = true;
        DebugFrames = newValue == null ? [] : _debugger?.Frames().ToArray() ?? [];
        // Match the selector's empty state so that the next pause always selects frame zero
        // after replacing ItemsSource, even on consecutive stops at the same depth.
        DebugFrame = newValue == null ? -1 : 0;
        if (newValue == null) DebugWatch = null;
    }

    partial void OnDebugFrameChanged(int value)
    {
        if (value < 0 || !IsDebugPaused) return;
        DebugWatch = _debugger?.Watch(ShowDebugText, value);
        OnPropertyChanged(nameof(CanInspectResult));
    }

    partial void OnShowDebugTextChanged(bool value)
    {
        if (IsDebugPaused) DebugWatch = _debugger?.Watch(value, DebugFrame);
    }

    [RelayCommand]
    private void ClearBreakpoints()
    {
        foreach (var node in Breakpoints) node.HasBreakpoint = false;
        OnPropertyChanged(nameof(Breakpoints));
    }

    private ScenarioModel? _graphDraft;
    public ScenarioModel Graph => _graphDraft ?? Scenario;
    public IReadOnlyDictionary<string, string> Dependencies
    {
        get
        {
            var items = ScenarioDependencies.Resolve(Graph, IsPreview ? null : InputValues.Values);
            items[Lang.Get("lang.kitopia.scenarios.format_label")] = $"v{ScenarioDependencies.CurrentFormat}";
            return items;
        }
    }
    public ObservableCollection<ScheduleRuleViewModel> Schedules { get; } = [];
    public ObservableCollection<ExternalTriggerRuleViewModel> ExternalTriggers { get; } = [];
    private bool _savingSchedules;
    [ObservableProperty] private bool _schedulesEnabled = true;

    public readonly record struct TriggerFields(bool Files, bool Processes, bool Schedule)
    {
        public bool Includes(string? bindingName, bool hotKey) => bindingName switch
        {
            "path" or "directory" or "change" => Files,
            "processName" or "pid" or "executable" => Processes,
            "scheduledTime" => Schedule,
            "window" or "x" or "y" => hotKey,
            _ => true // Flow, trigger kind and actual time are common to all sources.
        };
    }

    public TriggerFields ActiveTriggerFields { get; private set => SetProperty(ref field, value); }

    private void RefreshTriggerFields() => ActiveTriggerFields = new(
        ExternalTriggers.Any(rule => rule.Kind is ExternalTriggerRuleViewModel.TriggerKind.File
            or ExternalTriggerRuleViewModel.TriggerKind.Directory),
        ExternalTriggers.Any(rule => rule.Kind == ExternalTriggerRuleViewModel.TriggerKind.Process),
        SchedulesEnabled && Schedules.Count > 0);

    partial void OnSchedulesEnabledChanged(bool value) => ScheduleEdited();

    [ObservableProperty] private ObservableDictionary<string, CustomScenarioValue> _inputValues = new();
    private readonly HashSet<string> _autoCreatedInputNames = new(StringComparer.Ordinal);
    public ObservableDictionary<string, CustomScenarioValue> ManualInputs { get; } = new();

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(VerifyNodeCommand), nameof(StartDebugCommand))]
    private bool _canRunManually = true;

    public sealed partial class ActionSurfaceOption(ActionSurface surface, string label) : ObservableObject
    {
        public ActionSurface Surface { get; } = surface;
        public string Label { get; } = label;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CanSelect))]
        private bool _isSelected = surface is ActionSurface.Home or ActionSurface.Scenario;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CanSelect))]
        private bool _isCompatible = true;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CanSelect))]
        private bool _canAddWithoutConflict = true;

        public bool CanSelect => IsSelected || IsCompatible && CanAddWithoutConflict;

        [ObservableProperty] private bool _requiresInputAdapter;
    }

    public IReadOnlyList<ActionSurfaceOption> ActionSurfaceOptions { get; } =
    [
        new(ActionSurface.Home, "lang.kitopia.home"),
        new(ActionSurface.Search, "lang.kitopia.quick_search"),
        new(ActionSurface.QuickMenu, "lang.kitopia.mouse_quick_menu"),
        new(ActionSurface.Explorer, "lang.kitopia.scenario_explorer_entry"),
        new(ActionSurface.Scenario, "lang.kitopia.scenario_action_entry"),
        new(ActionSurface.ScreenCapture, "lang.kitopia.scenario_screenshot_entry")
    ];

    private Window _window;

    public TaskEditorViewModel()
    {
        Scenario.IsActive = true;
        InputValues.PropertyChanged += OnScenarioInputsChanged;
        foreach (var option in ActionSurfaceOptions)
            option.PropertyChanged += OnActionSurfaceOptionChanged;
        RefreshActionSurfaceOptions();
        Scenario.Values.CollectionChanged += VariablesChanged;
        Scenario.TempValue.CollectionChanged += VariablesChanged;

        PendingConnection = new PendingConnectionViewModel(this);

        WeakReferenceMessenger.Default.Register<CustomScenarioChangeMsg>(this,
            (a, e) =>
            {
                if (IsPreview || _savingSchedules || e.CustomScenario != Graph && !(e.CustomScenario == Scenario && e.Type == 1))
                {
                    return;
                }
                if (e.Name is nameof(ScenarioNodeBase.HasBreakpoint) or nameof(ScenarioNodeBase.IsDebugCurrent)) return;
                if (e.ConnectorItem != null && e.Name == nameof(ConnectorItem.IsConnected)) return;
                if (Dispatcher.UIThread.CheckAccess()) ApplyChange();
                else Dispatcher.UIThread.Post(ApplyChange);

                void ApplyChange()
                {
                    if (e.CustomScenario != Graph && !(e.CustomScenario == Scenario && e.Type == 1)) return;
                    IsModified = true;
                    if (e.Type == 1 || e.Name == nameof(ScenarioModel.Nodes) ||
                        e.ConnectorItem != null && e.ScenarioMethodNode?.ScenarioMethod is
                            { Type: ScenarioMethodType.Action } or { HasLocalItemInputs: true })
                        OnPropertyChanged(nameof(Dependencies));
                    if (e.Type == 1 || e.ConnectorItem is not { InputObject: not null }) return;

                    if (e.ScenarioMethodNode is { ScenarioMethod.HasPortCount: true } control &&
                        e.ConnectorItem == control.Input[1])
                    {
                        var value = Convert.ToInt32(e.ConnectorItem.InputObject.Value);
                        if (value is < 1 or > 10)
                        {
                            e.ConnectorItem.InputObject.Value = Math.Clamp(value, 1, 10);
                            return;
                        }
                        ResizeOutputs(Graph, e.ScenarioMethodNode, value);
                    }

                    if (e.ScenarioMethodNode is { ScenarioMethod.HasLocalItemInputs: true } node &&
                        e.ConnectorItem == node.Input[1] && node.Input[1].InputObject.IsSelf && !node.Input[1].IsConnected)
                        SynchronizeLocalItemInputs(Graph, node);
                    Graph.Run(realTime: true);
                }
            });
    }

    internal static void ResizeOutputs(ScenarioModel graph, ScenarioMethodNode node, int count)
    {
        if (node.ScenarioMethod.Type != ScenarioMethodType.OneToMany)
        {
            var branches = node.ScenarioMethod.Type == ScenarioMethodType.Switch;
            foreach (var edge in graph.Connections.Where(edge =>
                         edge.Target.Source == node && node.Input.IndexOf(edge.Target) >= count + 2 ||
                         branches && edge.Source.Source == node && node.Output.IndexOf(edge.Source) > count).ToArray())
                RemoveConnection(graph, edge);
            graph.ResizeControlInputs(node, count);
            return;
        }
        while (node.Output.Count > count)
        {
            var port = node.Output[^1];
            foreach (var edge in graph.Connections.Where(edge => edge.Source == port).ToArray())
                RemoveConnection(graph, edge);
            node.Output.RemoveAt(node.Output.Count - 1);
        }
        while (node.Output.Count < count)
            node.Output.Add(new ConnectorItem
            {
                Source = node,
                InputObject = new CustomScenarioValue(typeof(NodeConnectorClass), null!),
                Title = "lang.kitopia.stream_output",
                ConnectorType = ConnectorType.Output
            });
    }

    internal static void SynchronizeLocalItemInputs(ScenarioModel graph, ScenarioMethodNode node)
    {
        var onlyKey = node.Input[1].InputObject.Value as string;
        var child = onlyKey?.StartsWith("CustomScenario:", StringComparison.Ordinal) == true
            ? CustomScenarioManger.CustomScenarios.FirstOrDefault(scenario =>
                scenario.Uuid == onlyKey["CustomScenario:".Length..])
            : null;
        var definitions = child?.IsHaveInputValue == true ? child.InputValue : null;
        var parameterCount = definitions?.Count ?? 0;
        for (var index = 0; index < parameterCount; index++)
        {
            var (key, value) = definitions![index];
            if (node.Input.Count <= index + 2)
                node.Input.Add(new ConnectorItem
                {
                    Source = node,
                    InputObject = new CustomScenarioValue { SerializeType = value.SerializeType },
                    Title = key
                });

            var parameter = node.Input[index + 2];
            parameter.Title = key;
            parameter.InputObject.SerializeType = value.SerializeType;
            parameter.InputObject.ShowType = value.ShowType;
            if (parameter.InputObject.Value is CustomScenarioValue oldValue)
                parameter.InputObject.Value = oldValue.Value;
            if (parameter.InputObject.Value is not null &&
                !value.SerializeType.IsInstanceOfType(parameter.InputObject.Value))
                parameter.InputObject.Value = null;

            foreach (var connection in graph.Connections.Where(connection =>
                         connection.Target == parameter &&
                         !ScenarioGraph.CanConnect(connection.Source, parameter)).ToArray())
                RemoveConnection(graph, connection);
        }

        while (node.Input.Count > parameterCount + 2)
        {
            var parameter = node.Input[^1];
            foreach (var connection in graph.Connections.Where(connection =>
                         connection.Source == parameter || connection.Target == parameter).ToArray())
                RemoveConnection(graph, connection);
            node.Input.RemoveAt(node.Input.Count - 1);
        }
    }

    private IActionRegistry? _registry;
    public ScenarioMethodCategoryGroup ScenarioMethodCategoryGroup =>
        ScenarioMethodCategoryGroup.ForEditor(_registry ?? ServiceManager.Services?.GetService<IActionRegistry>(), Scenario);

    private void ActionsChanged(object? sender, EventArgs args) =>
        Dispatcher.UIThread.Post(() =>
        {
            OnPropertyChanged(nameof(ScenarioMethodCategoryGroup));
            OnPropertyChanged(nameof(Dependencies));
        });

    public bool IsSaveInLocal => CustomScenarioManger.CustomScenarios.Contains(Scenario);

    public PendingConnectionViewModel PendingConnection { get; }

    private void OnRootScenarioMethodCategoryGroupOnPropertyChanged(object? o,
        PropertyChangedEventArgs propertyChangedEventArgs)
    {
        OnPropertyChanged(nameof(ScenarioMethodCategoryGroup));
    }

    private bool PrepareManualRun()
    {
        if (!CanEdit || !CanRunManually || Scenario.IsOffline || Scenario.IsRunning || Graph.IsRunning) return false;
        if (!IsSaveInLocal || Graph != Scenario)
        {
            Graph.Name = Scenario.Name;
            Graph.TickIntervalSecond = Scenario.TickIntervalSecond;
            Graph.InputValue = CopyInputValues(InputValues);
            Graph.IsHaveInputValue = InputValues.Count != 0;
            Graph.AutoCreatedInputNames.Clear();
            Graph.AutoCreatedInputNames.UnionWith(_autoCreatedInputNames);
        }
        if (Graph.VerifyGraph()) return true;
        _ = ServiceManager.Services.GetService<INotificationService>()?.NotifyAsync(
            Lang.Get("lang.kitopia.scenarios"), Graph.InitError!, NotificationSeverity.Warning);
        return false;
    }

    private async Task RunEditorGraphAsync(ScenarioModel graph, CancellationToken token,
        Func<IReadOnlyDictionary<string, object?>, Task>? run = null)
    {
        // Drafts use exactly the registered action's input collection and cleanup, but are never
        // visible to hotkeys, triggers, MCP or other graphs. A saved action must still be current.
        var draft = graph != Scenario || !IsSaveInLocal;
        var registry = draft ? new ActionRegistry(ServiceManager.Services) : ServiceManager.Services.GetRequiredService<ActionRegistry>();
        using var registration = draft ? registry.Register(graph) : null;
        await registry.RunScenarioManuallyAsync(graph, token, run);
    }

    [RelayCommand(CanExecute = nameof(CanRunManually))]
    private async Task VerifyNode(CancellationToken cancellationToken)
    {
        if (!PrepareManualRun()) return;
        await RunEditorGraphAsync(Graph, cancellationToken);
    }

    [RelayCommand(CanExecute = nameof(CanRunManually))]
    private async Task StartDebug(CancellationToken cancellationToken)
    {
        if (VerifyNodeCommand.IsRunning || !PrepareManualRun()) return;
        var scenario = Graph;
        var session = new ScenarioDebugger(async () =>
            await Dispatcher.UIThread.InvokeAsync(() => { DebugNode = null; }));
        if (!scenario.Nodes.Any(node => node.HasBreakpoint && !node.BreakpointDisabled)) session.Pause();
        OnPropertyChanged(nameof(Breakpoints));
        session.Paused += OnPaused;
        _debugger = session;
        OnPropertyChanged(nameof(IsDebugging));
        OnPropertyChanged(nameof(CanEdit));
        Task? run = null;
        try
        {
            await RunEditorGraphAsync(scenario, cancellationToken,
                inputs => run = session.RunAsync(scenario, inputs, cancellationToken));
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            // RunCoreAsync reports execution failures. Input collection and validation happen earlier.
            if (run == null)
            {
                var notice = new NotificationMessage
                {
                    Title = Lang.Get("lang.kitopia.editor.debug"),
                    Body = error.Message,
                    Severity = NotificationSeverity.Error,
                    Duration = NotificationMessage.GetDefaultDuration(NotificationSeverity.Error)
                };
                if (_window is not null && ServiceManager.Services.GetService<IWindowFeedbackService>() is { } feedback)
                    feedback.Show(_window, notice);
                else
                    _ = ServiceManager.Services.GetService<INotificationService>()?.NotifyAsync(notice);
            }
        }
        finally
        {
            session.Paused -= OnPaused;
            DebugNode = null;
            ShowDebugText = false;
            _debugger = null;
            OnPropertyChanged(nameof(IsDebugging));
            OnPropertyChanged(nameof(CanEdit));
        }

        void OnPaused(ScenarioNodeBase node) => Dispatcher.UIThread.Post(() =>
        {
            if (_debugger == session && session.IsPaused && !cancellationToken.IsCancellationRequested)
                DebugNode = node;
        });
    }

    [RelayCommand]
    private void PauseDebug() => _debugger?.Pause();

    [RelayCommand]
    private void ResumeDebug(ScenarioDebugAction action)
    {
        if (DebugNode == null || action == ScenarioDebugAction.InspectResult && !CanInspectResult) return;
        DebugNode = null;
        _debugger?.Resume(action);
    }

    [RelayCommand]
    private void StopCustomScenario()
    {
        if (IsDebugging) StartDebugCommand.Cancel();
        else Graph.Stop();
    }

    [RelayCommand]
    private void AddNodes(ScenarioMethodNode scenarioMethodNode)
    {
        IsModified = true;
        var methodNode = scenarioMethodNode.Copy();

        Graph.Nodes.Add(methodNode);
    }

    public Size ArrangeNodes(IReadOnlyDictionary<ScenarioNodeBase, Size> sizes, Size viewport = default)
    {
        var (size, changed) = ArrangeNodes(Graph, sizes, viewport);
        if (changed && !IsPreview) IsModified = true;
        return size;
    }

    internal static (Size Size, bool Changed) ArrangeNodes(ScenarioModel graph,
        IReadOnlyDictionary<ScenarioNodeBase, Size> sizes, Size viewport = default)
    {
        const double margin = 32, columnGap = 96, rowGap = 40, bandGap = 120;
        var aspect = viewport.Height > 0 ? viewport.Width / viewport.Height : 1.6;
        var remaining = graph.Nodes.ToHashSet();
        var edges = graph.Connections.Where(c => remaining.Contains(c.Source.Source) && remaining.Contains(c.Target.Source));
        var outgoing = edges.ToLookup(c => c.Source.Source);
        var incoming = edges.ToLookup(c => c.Target.Source);
        var loose = new List<ScenarioNodeBase>();
        var top = margin;
        var right = margin;
        var bottom = margin;
        var changed = false;

        void Place(ScenarioNodeBase node, double x, double y)
        {
            var point = new Point(x, y);
            if (node.Location != point)
            {
                node.Location = point;
                changed = true;
            }
            right = Math.Max(right, x + sizes[node].Width);
            bottom = Math.Max(bottom, y + sizes[node].Height);
        }

        foreach (var start in graph.Nodes)
        {
            if (!remaining.Remove(start)) continue;
            if (!incoming.Contains(start) && !outgoing.Contains(start))
            {
                loose.Add(start);
                continue;
            }

            // Keep independent flows in separate bands, including their data dependencies.
            var component = new List<ScenarioNodeBase> { start };
            for (var i = 0; i < component.Count; i++)
            {
                var node = component[i];
                foreach (var edge in outgoing[node])
                    if (remaining.Remove(edge.Target.Source)) component.Add(edge.Target.Source);
                foreach (var edge in incoming[node])
                    if (remaining.Remove(edge.Source.Source)) component.Add(edge.Source.Source);
            }

            var pending = component.ToDictionary(n => n, n => incoming[n].Count());
            var ready = new Queue<ScenarioNodeBase>(component.Where(n => pending[n] == 0));
            var columns = new List<(List<ScenarioNodeBase> Nodes, double Width, double Height)>();
            while (pending.Count > 0)
            {
                // Follow unresolved predecessors into a cycle so downstream nodes stay on the right.
                if (ready.Count == 0)
                {
                    var current = pending.Keys.First();
                    var visited = new HashSet<ScenarioNodeBase>();
                    while (visited.Add(current))
                        current = incoming[current].First(edge => pending.ContainsKey(edge.Source.Source)).Source.Source;
                    ready.Enqueue(current);
                }
                var column = new List<ScenarioNodeBase>(ready.Count);
                for (var count = ready.Count; count > 0; count--)
                {
                    var node = ready.Dequeue();
                    pending.Remove(node);
                    column.Add(node);
                    foreach (var edge in outgoing[node].OrderBy(c => node is ScenarioMethodNode method ? method.Output.IndexOf(c.Source) : 0))
                    {
                        var next = edge.Target.Source;
                        if (pending.ContainsKey(next) && --pending[next] == 0) ready.Enqueue(next);
                    }
                }
                columns.Add((column, column.Max(n => sizes[n].Width),
                    column.Sum(n => sizes[n].Height) + rowGap * (column.Count - 1)));
            }

            // Prefer a break before a fork or after a join over wrapping several flow wires.
            var breaks = new double[columns.Count + 1];
            for (var i = 0; i < columns.Count; i++)
            {
                foreach (var node in columns[i].Nodes)
                {
                    foreach (var edge in outgoing[node])
                        breaks[i + 1] += edge.Source.InputObject.SerializeType == typeof(NodeConnectorClass) ? 360 : 70;
                    foreach (var edge in incoming[node])
                        breaks[i + 1] -= edge.Source.InputObject.SerializeType == typeof(NodeConnectorClass) ? 360 : 70;
                }
                breaks[i + 1] += breaks[i];
            }

            // Try balanced rows of whole columns. Score actual extents, not node counts:
            // tall branches and wide plugin controls otherwise dominate the fitted zoom.
            var width = columns.Sum(c => c.Width + columnGap);
            var tallest = columns.Max(c => c.Height);
            var best = Math.Max(width - columnGap, tallest * aspect);
            List<(int End, double Height)> bands = [(columns.Count, tallest)];
            for (var count = 2; columns.Count > 6 && count <= columns.Count / 3 &&
                 (tallest + (count - 1) * bandGap) * aspect < best; count++)
            {
                var candidate = new List<(int End, double Height)>(count);
                double widest = 0, totalHeight = -bandGap, left = width;
                var end = 0;
                for (var rows = count; rows > 0; rows--)
                {
                    var goal = left / rows;
                    double used = 0, height = 0;
                    var penalty = double.PositiveInfinity;
                    double span = 0, peak = 0;
                    for (var i = end; i <= columns.Count - rows; i++)
                    {
                        var column = columns[i];
                        span += column.Width + columnGap;
                        peak = Math.Max(peak, column.Height);
                        if (rows == 1 && i + 1 < columns.Count) continue;
                        var deviation = Math.Abs(span - goal);
                        if (span > goal && deviation > penalty) break;
                        var cost = deviation + Math.Max(0, breaks[i + 1]);
                        if (cost >= penalty) continue;
                        penalty = cost;
                        end = i + 1;
                        used = span;
                        height = peak;
                    }
                    left -= used;
                    widest = Math.Max(widest, used - columnGap);
                    totalHeight += height + bandGap;
                    candidate.Add((end, height));
                }
                var score = Math.Max(widest, totalHeight * aspect);
                if (score >= best) continue;
                best = score;
                bands = candidate;
            }

            var index = 0;
            foreach (var band in bands)
            {
                var x = margin;
                for (; index < band.End; index++)
                {
                    var column = columns[index];
                    var y = top + (band.Height - column.Height) / 2;
                    foreach (var node in column.Nodes)
                    {
                        Place(node, x, y);
                        y += sizes[node].Height + rowGap;
                    }
                    x += column.Width + columnGap;
                }
                top += band.Height + bandGap;
            }
        }

        if (loose.Count > 0)
        {
            var perRow = (int)Math.Ceiling(Math.Sqrt(loose.Count));
            for (var i = 0; i < loose.Count; i += perRow)
            {
                var x = margin;
                for (var j = i; j < Math.Min(i + perRow, loose.Count); j++)
                {
                    Place(loose[j], x, top);
                    x += sizes[loose[j]].Width + rowGap;
                }
                top = bottom + rowGap;
            }
        }
        return (new Size(right + margin, bottom + margin), changed);
    }

    [RelayCommand]
    private void CopyNode(ScenarioNodeBase scenarioMethodNode)
    {
        IsModified = true;
        if (Graph.Nodes.IndexOf(scenarioMethodNode) is 0 or 1) return;

        var methodNode = scenarioMethodNode.Copy();
        methodNode.Location = new Point(scenarioMethodNode.Location.X + 50, scenarioMethodNode.Location.Y + 50);
        Graph.Nodes.Add(methodNode);
    }

    [RelayCommand]
    private void DelNode(ScenarioNodeBase scenarioMethodNode)
    {
        if (!RemoveNode(Graph, scenarioMethodNode)) return;
        IsModified = true;
        Graph.Run(realTime: true);
    }

    internal static bool RemoveNode(ScenarioModel graph, ScenarioNodeBase node)
    {
        if (graph.Nodes.IndexOf(node) < 2) return false;
        foreach (var edge in graph.Connections.Where(e => e.Source.Source == node || e.Target.Source == node).ToArray())
            RemoveConnection(graph, edge);
        return graph.Nodes.Remove(node);
    }

    [RelayCommand]
    private void DelConnection(ConnectionItem connection)
    {
        RemoveConnection(Graph, connection);
        IsModified = true;
        Graph.Run(realTime: true);
    }

    internal static void RemoveConnection(ScenarioModel graph, ConnectionItem connection)
    {
        graph.Connections.Remove(connection);
        connection.Source.IsConnected = graph.Connections.Any(edge =>
            edge.Source == connection.Source || edge.Target == connection.Source);
        connection.Target.IsConnected = graph.Connections.Any(edge =>
            edge.Source == connection.Target || edge.Target == connection.Target);
        ScenarioGraph.InferTypes(graph);
    }


    [RelayCommand(CanExecute = nameof(IsModified))]
    private void SaveCustomScenario()
    {
        if (SaveScenario(cleanUnused: true))
        {
            IsModified = false;
            OnPropertyChanged(nameof(IsSaveInLocal));
        }
    }

    partial void OnScenarioChanged(ScenarioModel oldValue, ScenarioModel newValue)
    {
        oldValue.Values.CollectionChanged -= VariablesChanged;
        oldValue.TempValue.CollectionChanged -= VariablesChanged;
        newValue.Values.CollectionChanged += VariablesChanged;
        newValue.TempValue.CollectionChanged += VariablesChanged;
    }

    private void VariablesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (IsPreview) return;
        IsModified = true;
        OnPropertyChanged(nameof(Dependencies));
    }

    [RelayCommand]
    private void AddSchedule()
    {
        if (IsPreview) return;
        if (Schedules.Count == 0) SchedulesEnabled = true;
        var rule = new ScheduleRuleViewModel();
        rule.Edited += ScheduleEdited;
        Schedules.Add(rule);
        ScheduleEdited();
    }

    [RelayCommand]
    private void RemoveSchedule(ScheduleRuleViewModel rule)
    {
        if (IsPreview || !Schedules.Remove(rule)) return;
        rule.Edited -= ScheduleEdited;
        ScheduleEdited();
    }

    [RelayCommand]
    private void AddExternalTrigger()
    {
        if (IsPreview) return;
        var rule = new ExternalTriggerRuleViewModel();
        rule.Edited += ScheduleEdited;
        ExternalTriggers.Add(rule);
        ScheduleEdited();
    }

    [RelayCommand]
    private async Task PickExternalTrigger(ExternalTriggerRuleViewModel rule)
    {
        if (IsPreview) return;
        var services = ServiceManager.Services;
        var kind = rule.Kind;
        var title = Lang.Get(rule.PickerLabel);
        string? selected = kind switch
        {
            ExternalTriggerRuleViewModel.TriggerKind.File =>
                (await services.GetRequiredService<IFeatureFilePicker>().PickFilesAsync(
                    title, false)).FirstOrDefault(),
            ExternalTriggerRuleViewModel.TriggerKind.Directory =>
                (await services.GetRequiredService<IFeatureFilePicker>().PickFoldersAsync(
                    title, false)).FirstOrDefault(),
            ExternalTriggerRuleViewModel.TriggerKind.Process =>
                await services.GetRequiredService<IProcessPicker>().PickProcessAsync(
                    title, _window),
            _ => null
        };
        if (rule.Kind == kind && !string.IsNullOrWhiteSpace(selected)) rule.Value = selected;
    }

    [RelayCommand]
    private void RemoveExternalTrigger(ExternalTriggerRuleViewModel rule)
    {
        if (IsPreview || !ExternalTriggers.Remove(rule)) return;
        rule.Edited -= ScheduleEdited;
        ScheduleEdited();
    }

    private void ScheduleEdited()
    {
        RefreshTriggerFields();
        if (!IsPreview) IsModified = true;
    }

    private bool SaveScenario(bool cleanUnused = false)
    {
        if (IsPreview || Graph.IsRunning || IsDebugging || VerifyNodeCommand.IsRunning) return false;
        foreach (var rule in Schedules) rule.Refresh();
        foreach (var rule in ExternalTriggers) rule.Refresh();
        var needsInputs = SchedulesEnabled && Schedules.Count > 0 && InputValues.Count > 0;
        var externalNeedsInputs = ExternalTriggers.Count > 0 && InputValues.Count > 0;
        if (needsInputs || externalNeedsInputs || Schedules.Any(rule => rule.HasError) || ExternalTriggers.Any(rule => rule.HasError))
        {
            var notice = new NotificationMessage
            {
                Title = Lang.Get("lang.kitopia.scenario_save_failed"),
                Body = Lang.Get(needsInputs ? "lang.kitopia.schedule.inputs" :
                    externalNeedsInputs ? "lang.kitopia.external_trigger.inputs" :
                    ExternalTriggers.Any(rule => rule.HasError) ? "lang.kitopia.external_trigger.fix" : "lang.kitopia.schedule.fix"),
                Severity = NotificationSeverity.Warning,
                Duration = NotificationMessage.GetDefaultDuration(NotificationSeverity.Warning)
            };
            if (_window is not null && ServiceManager.Services?.GetService<IWindowFeedbackService>() is { } feedback)
                feedback.Show(_window, notice);
            else
                _ = ServiceManager.Services?.GetService<INotificationService>()?.NotifyAsync(notice);
            return false;
        }
        if (cleanUnused) CleanUnusedNode();
        var selected = SelectedEntries.Aggregate(ActionSurface.None, (surfaces, surface) => surfaces | surface);
        var original = Scenario.AutoTriggers;
        var wasEnabled = Scenario.SchedulesEnabled;
        var configured = Schedules.Select(rule => rule.Trigger).Concat(ExternalTriggers.Select(rule => rule.Trigger));
        var changed = !original.Where(IsEditorReservedTrigger).SequenceEqual(configured);
        var saved = false;
        try
        {
            _savingSchedules = true;
            Scenario.SchedulesEnabled = Schedules.Count == 0 || SchedulesEnabled;
            if (changed)
            {
                // Only an explicit save commits edited trigger rules.
                Scenario.AutoTriggers = [.. original.Where(trigger => !IsEditorReservedTrigger(trigger)),
                    .. Schedules.Select(rule => rule.Trigger!), .. ExternalTriggers.Select(rule => rule.Trigger!)];
            }
            saved = Scenario.SaveEditedEntries(selected, CopyInputValues(InputValues),
                new HashSet<string>(_autoCreatedInputNames, StringComparer.Ordinal), _graphDraft);
        }
        finally
        {
            if (!saved)
            {
                if (changed) Scenario.AutoTriggers = original;
                Scenario.SchedulesEnabled = wasEnabled;
            }
            _savingSchedules = false;
        }
        if (!saved) return false;
        foreach (var rule in Schedules) rule.SavedTrigger = rule.Trigger;
        if (_graphDraft != null)
        {
            _graphDraft.Dispose();
            _graphDraft = null;
            OnPropertyChanged(nameof(Graph));
        }
        OnPropertyChanged(nameof(Dependencies));
        return true;
    }

    private static bool IsEditorReservedTrigger(string trigger) =>
        ScenarioSchedule.IsReserved(trigger) || ScenarioExternalTrigger.IsReserved(trigger);

    private static ObservableDictionary<string, CustomScenarioValue> CopyInputValues(
        ObservableDictionary<string, CustomScenarioValue> source)
    {
        var inputs = new ObservableDictionary<string, CustomScenarioValue>();
        foreach (var (name, input) in source) inputs.Add(name, input);
        return inputs;
    }

    [RelayCommand(CanExecute = nameof(IsModified))]
    private void SaveAndQuitCustomScenario(Window window)
    {
        if (IsPreview) return;
        var owner = window ?? _window;
        var request = new NoticeDialogRequest
        {
            Title = Lang.Get("lang.kitopia.confirm_save_and_exit"),
            Body = Lang.Get("lang.kitopia.save_changes_and_exit"),
            Severity = NotificationSeverity.Warning,
            CanLightDismiss = false,
            Actions =
            [
                new NotificationAction { Label = Lang.Get("lang.kitopia.cancel") },
                new NotificationAction
                {
                    Label = Lang.Get("lang.kitopia.ok"),
                    IsPrimary = true,
                    Callback = () =>
                    {
                        Dispatcher.UIThread.InvokeAsync(() =>
                        {
                            if (SaveScenario(cleanUnused: true))
                            {
                                OnPropertyChanged(nameof(IsSaveInLocal));
                                IsModified = false;
                                owner.Close();
                            }
                        });
                    }
                }
            ]
        };
        if (owner is not null && ServiceManager.Services.GetService<IPromptService>() is { } prompt)
        {
            _ = prompt.ShowDialogAsync(owner, request);
        }
        else
        {
            _ = ServiceManager.Services.GetService<INotificationService>()?.NotifyAsync(new NotificationMessage
            {
                Title = request.Title,
                Body = request.Body,
                Severity = request.Severity,
                Duration = null,
                IsDismissible = false,
                Actions = request.Actions
            });
        }
    }

    [RelayCommand]
    private void CleanUnusedNode()
    {
        for (var i = Graph.Nodes.Count - 1; i >= 2; i--)
            if (!Graph.Nodes[i].IsUsed(Graph.Connections))
            {
                IsModified = true;
                DelNode(Graph.Nodes[i]);
            }
    }

    [RelayCommand]
    private void DisconnectConnector(ConnectorItem connector)
    {
        var connections = Graph.Connections.Where(e => e.Source == connector || e.Target == connector)
            .ToList();
        for (var i = connections.Count - 1; i >= 0; i--)
        {
            var connection = connections[i];
            RemoveConnection(Graph, connection);
            IsModified = true;
        }

        Graph.Run(realTime: true);
    }


    public void Load(ScenarioModel customScenario)
    {
        if (customScenario.IsOffline) throw new InvalidOperationException(customScenario.InitError);
        _graphDraft?.Dispose();
        _graphDraft = null;
        Scenario = customScenario;
        SchedulesEnabled = Scenario.SchedulesEnabled;
        foreach (var rule in Schedules) rule.Edited -= ScheduleEdited;
        Schedules.Clear();
        foreach (var trigger in Scenario.AutoTriggers.Where(ScenarioSchedule.IsReserved))
        {
            var rule = new ScheduleRuleViewModel(trigger);
            rule.Edited += ScheduleEdited;
            Schedules.Add(rule);
        }
        foreach (var rule in ExternalTriggers) rule.Edited -= ScheduleEdited;
        ExternalTriggers.Clear();
        foreach (var trigger in Scenario.AutoTriggers.Where(ScenarioExternalTrigger.IsReserved))
        {
            var rule = new ExternalTriggerRuleViewModel(trigger);
            rule.Edited += ScheduleEdited;
            ExternalTriggers.Add(rule);
        }
        RefreshTriggerFields();
        InputValues.PropertyChanged -= OnScenarioInputsChanged;
        InputValues = CopyInputValues(Scenario.InputValue);
        InputValues.PropertyChanged += OnScenarioInputsChanged;
        _autoCreatedInputNames.Clear();
        _autoCreatedInputNames.UnionWith(Scenario.AutoCreatedInputNames);
        var selected = Scenario.ActionSurfaces ?? ScenarioModel.DefaultActionSurfaces;
        foreach (var option in ActionSurfaceOptions)
        {
            option.PropertyChanged -= OnActionSurfaceOptionChanged;
            option.IsSelected = (selected & option.Surface) != 0;
            option.PropertyChanged += OnActionSurfaceOptionChanged;
        }
        var inputsChanged = Scenario.IsHaveInputValue != (InputValues.Count > 0);
        RefreshActionSurfaceOptions();
        IsModified = inputsChanged || ActionSurfaceOptions.Any(option =>
            option.IsSelected != ((selected & option.Surface) != 0));

        foreach (var scenarioConnection in Graph.Connections) scenarioConnection.Init(SplitConnection);
        foreach (var node in Graph.Nodes.OfType<ScenarioMethodNode>().Where(node =>
                     node.ScenarioMethod.HasLocalItemInputs && node.Input[1].InputObject.IsSelf && !node.Input[1].IsConnected))
            SynchronizeLocalItemInputs(Graph, node);
        Graph.Run(realTime: true);
        OnPropertyChanged(nameof(Dependencies));
    }

    [RelayCommand]
    private void Load(object window)
    {
        _window = (Window)window;
        if (_registry is not null) _registry.ActionsChanged -= ActionsChanged;
        _registry = ServiceManager.Services?.GetService<IActionRegistry>();
        if (_registry is not null) _registry.ActionsChanged += ActionsChanged;
        _window.Closed -= Window_Closed;
        _window.Closed += Window_Closed;
        ScenarioMethodCategoryGroup.RootScenarioMethodCategoryGroup.PropertyChanged -=
            OnRootScenarioMethodCategoryGroupOnPropertyChanged;
        ScenarioMethodCategoryGroup.RootScenarioMethodCategoryGroup.PropertyChanged +=
            OnRootScenarioMethodCategoryGroupOnPropertyChanged;
    }

    private void OnActionSurfaceOptionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_isApplyingEntryInputs || e.PropertyName != nameof(ActionSurfaceOption.IsSelected) ||
            sender is not ActionSurfaceOption option)
            return;

        _isApplyingEntryInputs = true;
        try
        {
            if (option.IsSelected && (!option.IsCompatible || !option.CanAddWithoutConflict))
            {
                option.IsSelected = false;
                return;
            }

            IsModified = true;
            if (option.IsSelected)
                AddEntryInputs(option.Surface, InputValues, _autoCreatedInputNames);
            else
                RemoveUnusedAutoCreatedInputs(SelectedEntries, InputValues, _autoCreatedInputNames);
        }
        finally
        {
            _isApplyingEntryInputs = false;
        }
        RefreshActionSurfaceOptions();
    }

    private static (string Name, Type Type)[] GetEntryInputs(ActionSurface surface) => surface switch
    {
        ActionSurface.Search => [("text", typeof(string)), ("inputs", typeof(InputData[]))],
        ActionSurface.QuickMenu => [("sourceWindow", typeof(nint))],
        ActionSurface.Explorer => [("files", typeof(IReadOnlyList<string>))],
        ActionSurface.ScreenCapture => [("capture", typeof(ScreenCaptureResult))],
        _ => []
    };

    private static bool CanReuseInput(Type existingType, Type requestedType) =>
        existingType == requestedType ||
        requestedType == typeof(IReadOnlyList<string>) && existingType == typeof(string[]);

    private static IEnumerable<(string Name, Type Type)> GetMissingEntryInputs(ActionSurface surface,
        IReadOnlyList<Type> inputTypes) => GetEntryInputs(surface)
        .Where(input => !inputTypes.Any(type => CanReuseInput(type, input.Type)));

    private IEnumerable<ActionSurface> SelectedEntries =>
        ActionSurfaceOptions.Where(option => option.IsSelected).Select(option => option.Surface);

    internal static void AddEntryInputs(ActionSurface surface, ObservableDictionary<string, CustomScenarioValue> inputs,
        HashSet<string> autoCreated)
    {
        var inputTypes = inputs.Values.Select(input => input.SerializeType).ToArray();
        foreach (var (name, type) in GetMissingEntryInputs(surface, inputTypes))
        {
            var inputName = name;
            var suffix = 2;
            while (inputs.ContainsKey(inputName)) inputName = name + suffix++;
            autoCreated.Add(inputName);
            inputs.Add(inputName, new CustomScenarioValue(type, null!));
        }
    }

    internal static void RemoveUnusedAutoCreatedInputs(IEnumerable<ActionSurface> selected,
        ObservableDictionary<string, CustomScenarioValue> inputs, HashSet<string> autoCreated)
    {
        var requiredTypes = selected.SelectMany(GetEntryInputs).Select(input => input.Type).ToArray();

        foreach (var name in autoCreated.ToArray())
        {
            if (inputs.TryGetValue(name, out var input) &&
                requiredTypes.Any(type => CanReuseInput(input.SerializeType, type))) continue;
            autoCreated.Remove(name);
            inputs.Remove(name);
        }
    }

    private void OnScenarioInputsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(InputValues.Count) or "Item[]") || _isApplyingEntryInputs) return;

        IsModified = true;
        _autoCreatedInputNames.IntersectWith(InputValues.Keys);
        RefreshActionSurfaceOptions();
    }

    private void RefreshActionSurfaceOptions()
    {
        var inputTypes = InputValues.Values.Select(input => input.SerializeType).ToArray();
        var compatible = ScenarioModel.GetCompatibleActionSurfaces(inputTypes);
        if (ActionSurfaceOptions.Any(option => option.IsSelected && (compatible & option.Surface) == 0))
        {
            _isApplyingEntryInputs = true;
            try
            {
                foreach (var option in ActionSurfaceOptions)
                    if ((compatible & option.Surface) == 0) option.IsSelected = false;
                RemoveUnusedAutoCreatedInputs(SelectedEntries, InputValues, _autoCreatedInputNames);
            }
            finally
            {
                _isApplyingEntryInputs = false;
            }
            inputTypes = InputValues.Values.Select(input => input.SerializeType).ToArray();
            compatible = ScenarioModel.GetCompatibleActionSurfaces(inputTypes);
        }

        var connectionCount = Graph.Connections.Count;
        SynchronizeEntryPorts();
        if (Graph.Connections.Count != connectionCount) Graph.Run(realTime: true);
        OnPropertyChanged(nameof(Dependencies));
        CanRunManually = (compatible & ActionSurface.Home) != 0;
        var selected = SelectedEntries.Aggregate(ActionSurface.None, (surfaces, surface) => surfaces | surface);
        foreach (var option in ActionSurfaceOptions)
        {
            option.IsCompatible = (compatible & option.Surface) != 0;
            option.RequiresInputAdapter = option.Surface == ActionSurface.Home && option.IsCompatible &&
                inputTypes.Length > 0;
            var projected = ScenarioModel.GetCompatibleActionSurfaces(inputTypes.Concat(
                GetMissingEntryInputs(option.Surface, inputTypes).Select(input => input.Type)));
            var requested = selected | option.Surface;
            option.CanAddWithoutConflict = !option.IsCompatible || option.IsSelected ||
                (projected & requested) == requested;
        }
    }

    private void SynchronizeEntryPorts()
    {
        if (Graph.Nodes.FirstOrDefault() is not ScenarioMethodNode start) return;
        // A registered scenario can still run while its entry ports are being edited.
        if (_graphDraft == null && IsSaveInLocal &&
            (start.Output.Count(port => port.BindingName != null) != InputValues.Count ||
             start.Output.Any(port => port.BindingName is { } name &&
                 (!InputValues.TryGetValue(name, out var input) || input.SerializeType != port.InputObject.SerializeType))))
        {
            var draft = new ScenarioModel
            {
                Uuid = Scenario.Uuid, AutoTriggers = Scenario.AutoTriggers, Values = Scenario.Values, TempValue = Scenario.TempValue,
                Dependencies = Scenario.Dependencies, AutoDependencyNames = Scenario.AutoDependencyNames
            };
            ScenarioGraph.CopyGraph(Scenario, draft, SplitConnection);
            foreach (var (original, copy) in Scenario.Nodes.Zip(draft.Nodes))
            {
                copy.HasBreakpoint = original.HasBreakpoint;
                copy.BreakpointDisabled = original.BreakpointDisabled;
            }
            _graphDraft = draft;
            OnPropertyChanged(nameof(Graph));
        }
        ManualInputs.Clear();
        foreach (var (name, value) in InputValues)
            if (!_autoCreatedInputNames.Contains(name)) ManualInputs.Add(name, value);
        SynchronizeEntryPorts(Graph, InputValues, _autoCreatedInputNames);
        if (_graphDraft != null) _graphDraft.InputValue = InputValues;
    }

    internal static void SynchronizeEntryPorts(ScenarioModel graph,
        ObservableDictionary<string, CustomScenarioValue> inputs, HashSet<string> autoCreated)
    {
        var start = (ScenarioMethodNode)graph.Nodes[0];
        foreach (var port in start.Output.Where(port => port.BindingName != null || port.EntrySource != null).ToArray())
        {
            if (port.EntrySource is { } source && autoCreated.Contains(source)) continue;
            if (port.BindingName != null && inputs.TryGetValue(port.BindingName, out var value) &&
                value.SerializeType == port.InputObject.SerializeType) continue;
            foreach (var connection in graph.Connections.Where(edge => edge.Source == port).ToArray())
                RemoveConnection(graph, connection);
            start.Output.Remove(port);
        }

        foreach (var (name, value) in inputs)
        {
            var automatic = autoCreated.Contains(name);
            if (start.Output.Any(port => port.BindingName == name)) continue;
            start.Output.Add(new ConnectorItem
            {
                Source = start, ConnectorType = ConnectorType.Output, BindingName = name,
                Title = automatic ? ScenarioMethod.InputLabel(value.SerializeType) : name,
                IsAdvanced = automatic && value.SerializeType == typeof(InputData[]),
                InputObject = new CustomScenarioValue(value.SerializeType, null!)
            });
            if (!automatic) continue;
            void Extra(Type type, string label, bool advanced = true) => start.Output.Add(new ConnectorItem
            {
                Source = start, ConnectorType = ConnectorType.Output, EntrySource = name,
                Title = label, IsAdvanced = advanced, InputObject = new CustomScenarioValue(type, null!)
            });
            if (value.SerializeType == typeof(ScreenCaptureResult))
            {
                Extra(typeof(ScreenCaptureInfo), "lang.kitopia.nodes.area");
                Extra(typeof(nint), "lang.kitopia.scenario_input_window_handle");
            }
            else if (value.SerializeType == typeof(InputData[]))
            {
                Extra(typeof(ScreenCaptureResult), "lang.kitopia.nodes.picture", false);
                Extra(typeof(IReadOnlyList<string>), "lang.kitopia.scenario_input_file_paths", false);
            }
            else if (value.SerializeType == typeof(IReadOnlyList<string>)) Extra(typeof(string), "lang.kitopia.nodes.folder");
        }
        start.RefreshEntryOptions();
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        if (IsDebugging) StartDebugCommand.Cancel();
        VerifyNodeCommand.Cancel();
        _graphDraft?.Dispose();
        if (_registry is not null) _registry.ActionsChanged -= ActionsChanged;
        Scenario.Values.CollectionChanged -= VariablesChanged;
        Scenario.TempValue.CollectionChanged -= VariablesChanged;
        foreach (var option in ActionSurfaceOptions)
            option.PropertyChanged -= OnActionSurfaceOptionChanged;
        InputValues.PropertyChanged -= OnScenarioInputsChanged;
        _window.Closed -= Window_Closed;
        WeakReferenceMessenger.Default.UnregisterAll(this);
        ScenarioMethodCategoryGroup.RootScenarioMethodCategoryGroup.PropertyChanged -=
            OnRootScenarioMethodCategoryGroupOnPropertyChanged;
    }

    [RelayCommand]
    public void ReloadScenario(CancelEventArgs e)
    {
        if (IsPreview) return;
        if (IsDebugging) StartDebugCommand.Cancel();
        if (IsModified)
        {
            e.Cancel = true;
            if (!IsDebugging) Graph.Stop();
            var request = new NoticeDialogRequest
            {
                Title = Lang.Get("lang.kitopia.exit_without_saving"),
                Body = Lang.Get("lang.kitopia.exit_without_saving_changes"),
                Severity = NotificationSeverity.Warning,
                CanLightDismiss = false,
                Actions =
                [
                    new NotificationAction { Label = Lang.Get("lang.kitopia.cancel"), Callback = () => e.Cancel = true },
                    new NotificationAction
                    {
                        Label = Lang.Get("lang.kitopia.discard_changes"),
                        Callback = () =>
                        {
                            Dispatcher.UIThread.InvokeAsync(() =>
                            {
                                CustomScenarioManger.Reload(Scenario);
                                IsModified = false;
                                _window.Close();
                            });
                        }
                    },
                    new NotificationAction
                    {
                        Label = Lang.Get("lang.kitopia.save_and_exit"),
                        IsPrimary = true,
                        Callback = () =>
                        {
                            Dispatcher.UIThread.InvokeAsync(() =>
                            {
                                if (SaveScenario())
                                {
                                    IsModified = false;
                                    _window.Close();
                                }
                            });
                        }
                    }
                ]
            };
            if (_window is not null && ServiceManager.Services.GetService<IPromptService>() is { } prompt)
            {
                _ = prompt.ShowDialogAsync(_window, request);
            }
            else
            {
                _ = ServiceManager.Services.GetService<INotificationService>()?.NotifyAsync(new NotificationMessage
                {
                    Title = request.Title,
                    Body = request.Body,
                    Severity = request.Severity,
                    Duration = null,
                    IsDismissible = false,
                    Actions = request.Actions
                });
            }
        }
    }

    public void Connect(ConnectorItem source, ConnectorItem target, bool toFirstVerify = true)
    {
        if (!TryConnect(Graph, source, target, SplitConnection)) return;
        IsModified = true;
        if (toFirstVerify) Graph.Run(realTime: true);
    }

    internal static bool TryConnect(ScenarioModel graph, ConnectorItem source, ConnectorItem target,
        Action<ConnectionItem, Point>? split)
    {
        if (!ScenarioGraph.CanConnect(source, target)) return false;
        if (source.ConnectorType == ConnectorType.Input || target.ConnectorType == ConnectorType.Output)
            (source, target) = (target, source);
        if (ScenarioGraph.WouldCreateCycle(graph.Connections, source, target) ||
            graph.Connections.Any(e => e.Source == source && e.Target == target)) return false;

        var isFlow = source.InputObject.SerializeType == typeof(NodeConnectorClass);
        foreach (var connection in graph.Connections.Where(connection =>
                     isFlow ? connection.Source == source : connection.Target == target).ToArray())
            RemoveConnection(graph, connection);

        var connectionItem = new ConnectionItem { Source = source, Target = target };
        if (split != null) connectionItem.Init(split);
        graph.Connections.Add(connectionItem);
        ScenarioGraph.InferTypes(graph);
        return true;
    }

    [RelayCommand]
    public async Task ChangeIcon(Control control)
    {
        var openFilePickerAsync = await TopLevel.GetTopLevel(control).StorageProvider.OpenFilePickerAsync(
            new FilePickerOpenOptions
            {
                FileTypeFilter = [new FilePickerFileType(Lang.Get("lang.kitopia.image")) { Patterns = ["*.png", "*.jpg", "*.ico"] }]
            });

        if (openFilePickerAsync.Count == 0) return;
        await using var input = await openFilePickerAsync[0].OpenReadAsync();
        await SaveIconAsync(input);
    }

    internal async Task SaveIconAsync(Stream input)
    {
        var path = KitopiaPaths.GetCustomScenarioIconPath(Scenario.Uuid);
        var temporary = path + ".tmp";
        try
        {
            await using (var output = File.Create(temporary))
                await input.CopyToAsync(output);
            File.Move(temporary, path, true);
        }
        finally { File.Delete(temporary); }
        // A first selection has no previous Icon to clear, so the converter won't be triggered by setting null.
        ServiceManager.Services?.GetService<IAppToolService>()?.LoadIcon(Scenario);
        var registry = ServiceManager.Services?.GetService<IActionRegistry>();
        if (registry?.Find(Scenario.Definition.Id)?.Definition.Surfaces.HasFlag(ActionSurface.Explorer) == true)
            PluginOverall.UpdateContextMenu(registry, ServiceManager.Services.GetService<IExplorerContextMenuConfiger>());
    }

    public void SplitConnection(ConnectionItem connection, Point location)
    {
        var knot = new KnotNodeViewModel
        {
            Location = location
        };
        knot.Connector = new ConnectorItem
        {
            ConnectorType = ConnectorType.Both,
            Source = knot,
            InputObject = new CustomScenarioValue
            {
                SerializeType = connection.Source.InputObject.SerializeType,
                ShowType = connection.Source.InputObject.ShowType,
                Value = null
            }
        };

        Graph.Nodes.Add(knot);

        Connect(connection.Source, knot.Connector, false);
        Connect(knot.Connector, connection.Target, false);
        DelConnection(connection);
    }


    [RelayCommand]
    public async Task StartDragging(PointerPressedEventArgs args)
    {
        if (((Control)args.Source).GetParentOfType<ComboBox>() is not null)
        {
            return;
        }
        if (args.Source is Control border)
        {
            var parentOfType = border.GetParentOfType<Control>("Node");
            if (args.Properties.IsLeftButtonPressed)
            {
                try
                {
                    CurrentDragPayload = parentOfType.DataContext;
                    var item = new DataTransferItem();
                    item.SetText(DragDataMarker);
                    var data = new DataTransfer();
                    data.Add(item);
                    await DragDrop.DoDragDropAsync(args, data, DragDropEffects.Copy);
                    CurrentDragPayload = null;
                    // var renderTargetBitmap =
                    //     new RenderTargetBitmap(new PixelSize((int)parentOfType.Bounds.Width,
                    //         (int)parentOfType.Bounds.Height));
                    // renderTargetBitmap.Render(parentOfType);
                    //Cursor.Dispose();
                    //Cursor = new Cursor(renderTargetBitmap,new PixelPoint((int)(renderTargetBitmap.Size.Width/2),(int)(renderTargetBitmap.Size.Height/2)));
                }
                catch (Exception exception)
                {
                    Console.WriteLine(exception);
                }
            }
        }
    }

    #region 自定义关键词

    [RelayCommand]
    private void DelKey(string key)
    {
        Scenario.Keys.Remove(key);
        IsModified = true;
    }

    [RelayCommand]
    private void AddKey(string key)
    {
        if (Scenario.Keys.Contains(key)) return;

        Scenario.Keys.Add(key);

        IsModified = true;
    }

    #endregion

    #region 入参

    [NotifyPropertyChangedFor(nameof(InputValueCanAdd))]
    [NotifyCanExecuteChangedFor(nameof(AddInputValueCommand))]
    [ObservableProperty]
    private string? _inputValueValue = string.Empty;

    [NotifyPropertyChangedFor(nameof(InputValueCanAdd))]
    [NotifyCanExecuteChangedFor(nameof(AddInputValueCommand))]
    [ObservableProperty]
    private CustomScenarioValueTuple _inputValueType;

    private bool InputValueCanAdd => !string.IsNullOrEmpty(InputValueValue);

    [RelayCommand(CanExecute = nameof(InputValueCanAdd))]
    private void AddInputValue()
    {
        if (InputValueValue != null && InputValues.ContainsKey(InputValueValue)) return;


        InputValues.Add(InputValueValue, new CustomScenarioValue(InputValueType.Type, null));
        OnPropertyChanged(nameof(Scenario));
        InputValueValue = null;
        IsModified = true;
    }

    [RelayCommand]
    private void DelInputValue(string key)
    {
        InputValues.Remove(key);

        IsModified = true;
    }

    #endregion
}
