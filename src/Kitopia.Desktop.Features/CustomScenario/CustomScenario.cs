#region

using Kitopia.Feature.Localization;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Text.Json.Serialization;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Kitopia.Desktop.Features.CustomScenario.Services;
using Kitopia.Desktop.Features.Services;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Services.HotKey;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.Utils;
using Microsoft.Extensions.DependencyInjection;
using OpenCvSharp;
using PluginCore;
using PluginCore.CustomScenario;
using PluginCore.SearchWindow.InputData;
using Serilog;

#endregion

namespace Kitopia.Desktop.Features.CustomScenario;

public partial class CustomScenario : ObservableRecipient, IDisposable, IAsyncDisposable, IAction {
    private static readonly ILogger Logger = LogManager.Logger.ForContext<CustomScenario>();

    [JsonIgnore] [ObservableProperty] private ObservableCollection<string> _autoTriggers = new();
    private CancellationTokenSource _cancellationTokenSource = new();

    [ObservableProperty] private string _description = "";
    [ObservableProperty] private ObservableCollection<string> _tags = new();

    [property: JsonIgnore] [JsonIgnore] [ObservableProperty]
    private Bitmap? _icon;

    private readonly object _runGate = new();
    private string[]? _savedTriggers;
    public bool SchedulesEnabled { get; set; } = true;
    private bool _savedSchedulesEnabled;
    private ScenarioSchedule[] _schedules = [];
    private long _lastCheckedMinute;
    private Task? _runTask;
    private readonly HashSet<Mat> _runImages = new(ReferenceEqualityComparer.Instance);
    private bool _disposed;
    private ObservableCollection<ScenarioNodeBase> _nodes = new();
    private readonly HashSet<ScenarioNodeBase> _attachedNodes = new();

    [JsonIgnore] [ObservableProperty] private bool _isRunning;

    [JsonIgnore]
    public bool IsRemoteDebugging { get; internal set => SetProperty(ref field, value); }

    [JsonIgnore] [ObservableProperty] private DateTime _lastRun;

    [JsonIgnore] [ObservableProperty] private string _name = "情景";


    /// <summary>
    ///     手动执行
    /// </summary>
    [JsonIgnore] [ObservableProperty] private bool _executionManual = true;

    [JsonIgnore] [ObservableProperty] private bool _hasInit = true;
    [JsonIgnore] [ObservableProperty] private string? _initError;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRunManually))]
    private ObservableDictionary<string, CustomScenarioValue> _inputValue = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRunManually))]
    private bool _isHaveInputValue;

    [JsonIgnore] [ObservableProperty] private ObservableCollection<string> _keys = new();

    //ActiveHotKey
    [JsonIgnore] [ObservableProperty] private HotKeyModel? _runHotKey;

    [JsonIgnore] [ObservableProperty] private HotKeyModel? _stopHotKey;
    [JsonIgnore] [property: JsonIgnore] [ObservableProperty]
    private ObservableDictionary<string, CustomScenarioValue> _tempValue = new();


    [JsonIgnore] [ObservableProperty] private double? _tickIntervalSecond = 5;

    [JsonIgnore] [ObservableProperty] private ObservableDictionary<string, CustomScenarioValue> _values = new();

    public CustomScenario() {
        PropertyChanged += CustomScenarioPropertyChangedEventHandler;
        AttachNodesCollection(Nodes);

        WeakReferenceMessenger.Default.Register<HotKeyChanged>(this, static (recipient, message) => {
            var scenario = (CustomScenario)recipient;
            if (message.Kind != HotKeyChangeKind.Updated) return;
            var matchesRun = scenario.RunHotKey?.UUID == message.Uuid;
            var matchesStop = scenario.StopHotKey?.UUID == message.Uuid;
            if (!matchesRun && !matchesStop) return;
            var model = ServiceManager.Services.GetRequiredService<IHotKetImpl>().GetByUuid(message.Uuid);
            if (matchesRun) scenario.RunHotKey = model;
            if (matchesStop) scenario.StopHotKey = model;
            scenario.SaveRuntimeChanges();
        });
    }

    public Dictionary<string, string> Dependencies { get; set; } = new(StringComparer.Ordinal);

    [JsonInclude]
    internal HashSet<string> AutoDependencyNames { get; set; } = new(StringComparer.Ordinal);

    public string Uuid { get; init; } = Guid.NewGuid()
        .ToString();

    internal const ActionSurface DefaultActionSurfaces =
        ActionSurface.Home | ActionSurface.Search | ActionSurface.QuickMenu | ActionSurface.Scenario;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ActionSurface? ActionSurfaces { get; set; }

    [JsonInclude]
    internal HashSet<string> AutoCreatedInputNames { get; private set; } = new(StringComparer.Ordinal);

    [JsonIgnore]
    public ActionDefinition Definition => new()
    {
        Id = $"scenario/{Uuid}",
        Name = Name,
        Description = Description,
        Category = "lang.kitopia.scenarios",
        IconSymbol = 0xe065,
        Order = 500,
        Surfaces = (ActionSurfaces ?? DefaultActionSurfaces) & CompatibleActionSurfaces,
        Inputs = IsHaveInputValue
            ? InputValue.Select(pair =>
            {
                var type = GetActionInputType(pair.Value.SerializeType);
                return new ActionInputDefinition(pair.Key, type, Required: true,
                    Multiple: type == ActionInputType.Files,
                    RequestIfMissing: type is ActionInputType.Files or ActionInputType.Image or ActionInputType.ScreenCapture);
            }).ToArray()
            : []
    };

    [JsonIgnore]
    public bool CanRunManually => (CompatibleActionSurfaces & ActionSurface.Home) != 0;

    internal ActionSurface CompatibleActionSurfaces => GetCompatibleActionSurfaces(
        IsHaveInputValue ? InputValue.Values.Select(input => input.SerializeType) : []);

    internal static ActionSurface GetCompatibleActionSurfaces(IEnumerable<Type> inputTypes)
    {
        var compatible = DefaultActionSurfaces | ActionSurface.Explorer | ActionSurface.ScreenCapture;
        foreach (var type in inputTypes)
        {
            compatible &= GetActionInputType(type) switch
            {
                ActionInputType.ScreenCapture or ActionInputType.Image =>
                    ActionSurface.Home | ActionSurface.Search | ActionSurface.ScreenCapture | ActionSurface.Scenario,
                ActionInputType.Files => DefaultActionSurfaces | ActionSurface.Explorer,
                ActionInputType.Window => ActionSurface.QuickMenu | ActionSurface.Scenario,
                ActionInputType.Text => ActionSurface.Search | ActionSurface.Scenario,
                _ when type == typeof(InputData[]) => ActionSurface.Search | ActionSurface.Scenario,
                _ => ActionSurface.Scenario
            };
        }
        return compatible;
    }

    private static ActionInputType GetActionInputType(Type type)
    {
        if (type == typeof(ScreenCaptureResult)) return ActionInputType.ScreenCapture;
        if (type == typeof(Mat)) return ActionInputType.Image;
        if (type == typeof(string[]) || type == typeof(IReadOnlyList<string>)) return ActionInputType.Files;
        if (type == typeof(nint)) return ActionInputType.Window;
        return type == typeof(string) ? ActionInputType.Text : ActionInputType.Value;
    }

    internal ActionContext BindSurfaceInputs(ActionContext context)
    {
        if (!IsHaveInputValue || context.Origin == ActionOrigin.Scenario || context.Values.Count == 0)
            return context;

        var values = new Dictionary<string, object?>(context.Values, StringComparer.Ordinal);
        var searchInputs = context.GetValue<InputData[]>("inputs");
        var image = context.GetValue<Mat>("image") ?? searchInputs?
            .Where(item => item.InputType == InputType.图像).Select(item => item.Data).OfType<Mat>().FirstOrDefault();
        foreach (var (name, input) in InputValue)
        {
            if (context.GetValue(name) is { } supplied &&
                (input.SerializeType.IsInstanceOfType(supplied) ||
                 input.SerializeType == typeof(string[]) && supplied is IReadOnlyList<string>))
                continue;

            var suppliedBySurface = GetActionInputType(input.SerializeType) switch
            {
                ActionInputType.ScreenCapture => context.GetValue("capture") ??
                    (image is null ? null : new ScreenCaptureResult { Source = image }),
                ActionInputType.Image => image ?? context.GetValue<ScreenCaptureResult>("capture").Source,
                ActionInputType.Files => context.GetValue<IReadOnlyList<string>>("files") ?? searchInputs?
                    .Where(item => item.InputType is InputType.文件 or InputType.目录)
                    .Select(item => item.Data).OfType<string>().ToArray(),
                ActionInputType.Window => context.GetValue("sourceWindow"),
                ActionInputType.Text => context.GetValue("text"),
                _ when input.SerializeType == typeof(InputData[]) => searchInputs,
                _ => null
            };
            if (suppliedBySurface is not null) values[name] = suppliedBySurface;
            else values.Remove(name);
        }

        return new ActionContext(context.Origin, values, context.Query);
    }

    public ActionAvailability GetAvailability(ActionContext context) =>
        _disposed ? ActionAvailability.Unavailable("情景已卸载。") :
        !HasInit ? ActionAvailability.Unavailable(InitError ?? "情景无法执行。") :
        IsRunning ? ActionAvailability.Unavailable("情景已在运行中。") : ActionAvailability.Available;

    public IEnumerable<ActionSuggestion> GetSuggestions(ActionContext context)
    {
        var idQuery = context.Query;
        var matchesId = idQuery is { } value && value.Contains('/') &&
                        Definition.Id.Contains(value, StringComparison.OrdinalIgnoreCase);
        return context.MatchesQuery(Name) || matchesId
            ? [new ActionSuggestion(Name, context.Values, Description, Definition.IconSymbol)]
            : [];
    }

    public async ValueTask ExecuteAsync(ActionContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        await RunAsync(context.Values, cancellationToken).ConfigureAwait(false);
    }


    public ObservableCollection<ScenarioNodeBase> Nodes {
        get => _nodes;
        set {
            if (ReferenceEquals(_nodes, value)) return;
            DetachNodesCollection(_nodes);
            _nodes = value ?? new ObservableCollection<ScenarioNodeBase>();
            AttachNodesCollection(_nodes);
        }
    }

    public ObservableCollection<ConnectionItem> Connections { get; set; } = new();

    [JsonPropertyName(nameof(TempValue))]
    public ObservableDictionary<string, CustomScenarioValue> PersistedTempValue
    {
        get
        {
            var definitions = new ObservableDictionary<string, CustomScenarioValue>();
            foreach (var (name, value) in TempValue)
                definitions.Add(name, new CustomScenarioValue
                {
                    SerializeType = value.SerializeType,
                    ShowType = value.ShowType,
                    IsSelf = value.IsSelf
                });
            return definitions;
        }
        set => TempValue = value ?? new ObservableDictionary<string, CustomScenarioValue>();
    }
    internal bool SaveEditedEntries(ActionSurface? surfaces,
        ObservableDictionary<string, CustomScenarioValue> inputs, HashSet<string> autoCreatedInputNames,
        CustomScenario? graphDraft, bool includeSettings = false)
    {
        lock (_runGate)
        {
            if (_disposed) return false;
            var settings = (Name, Description, AutoTriggers, Values, TempValue);
            var dependencies = (Dependencies, AutoDependencyNames);
            var previousNodes = Nodes;
            var previousConnections = Connections;
            if (graphDraft != null && (IsRunning || _runTask is { IsCompleted: false })) return false;
            var editedNodes = graphDraft?.Nodes;
            var previousSurfaces = ActionSurfaces;
            var previousInputs = InputValue;
            var previousHasInputs = IsHaveInputValue;
            var previousAutoCreatedInputNames = AutoCreatedInputNames;
            var saved = false;
            try
            {
                if (graphDraft != null)
                {
                    // Only one scenario owns each input handler.
                    graphDraft.Nodes = [];
                    Nodes = editedNodes!;
                    Connections = graphDraft.Connections;
                    if (includeSettings)
                    {
                        (Dependencies, AutoDependencyNames) = (graphDraft.Dependencies, graphDraft.AutoDependencyNames);
                        (Name, Description, AutoTriggers, Values, TempValue) = (graphDraft.Name, graphDraft.Description,
                            graphDraft.AutoTriggers, graphDraft.Values, graphDraft.TempValue);
                    }
                }
                ActionSurfaces = surfaces;
                InputValue = inputs;
                IsHaveInputValue = inputs.Count != 0;
                AutoCreatedInputNames = autoCreatedInputNames;
                // MCP submits its validated settings snapshot. The desktop editor uses the final graph.
                if (!includeSettings)
                {
                    Dependencies = ScenarioDependencies.Collect(this);
                    AutoDependencyNames = new(Dependencies.Keys, StringComparer.Ordinal);
                }
                saved = CustomScenarioManger.Save(this);
                return saved;
            }
            finally
            {
                if (!saved)
                {
                    (Dependencies, AutoDependencyNames) = dependencies;
                    if (graphDraft != null)
                    {
                        Nodes = previousNodes;
                        Connections = previousConnections;
                        graphDraft.Nodes = editedNodes!;
                        if (includeSettings) (Name, Description, AutoTriggers, Values, TempValue) = settings;
                    }
                    ActionSurfaces = previousSurfaces;
                    InputValue = previousInputs;
                    IsHaveInputValue = previousHasInputs;
                    AutoCreatedInputNames = previousAutoCreatedInputNames;
                }
            }
        }
    }

    public event EventHandler Saved;

    internal void NotifySaved() {
        Saved?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void InitHotKeyUiCommand(HotKeyModel? hotKeyModel) {
        if (hotKeyModel == null) return;
        if (hotKeyModel.UUID == RunHotKey.UUID)
            ServiceManager.Services.GetService<IHotKetImpl>()!.Register(hotKeyModel, RunFromHotKey, false);

        if (hotKeyModel.UUID == StopHotKey.UUID)
            ServiceManager.Services.GetService<IHotKetImpl>()!.Register(hotKeyModel, _ => Stop(), false);
    }

    public void InitHotKey() {
        RunHotKey ??= new HotKeyModel {
            MainName = "Kitopia情景", Name = $"{Uuid}_开始快捷键", IsSelectCtrl = false, IsSelectAlt = false,
            IsSelectWin = false,
            IsSelectShift = false, SelectKey = EKey.未设置
        };
        StopHotKey ??= new HotKeyModel {
            MainName = "Kitopia情景", Name = $"{Uuid}_停止快捷键", IsSelectCtrl = false, IsSelectAlt = false,
            IsSelectWin = false,
            IsSelectShift = false, SelectKey = EKey.未设置
        };
        var hotKeys = ServiceManager.Services.GetService<IHotKetImpl>()!;
        if (RunHotKey.IsEnabled)
        {
            if (ConfigManger.IsFirstRunSetupPending)
                hotKeys.RegisterDeferred(RunHotKey, RunFromHotKey);
            else if (!hotKeys.Register(RunHotKey, RunFromHotKey)) {
                
                ServiceManager.Services.GetService<IToastService>()!.Show(new DialogContent {
                    Title = Lang.Format("lang.kitopia.messages.unable_to_set_hotkey_value", RunHotKey.Name),
                    Content = Lang.Get("lang.kitopia.choose_another_hotkey_this_key_combination_is_already_in_use"),
                    CloseButtonText = Lang.Get("lang.kitopia.close"),
                    PrimaryButtonText = Lang.Get("lang.kitopia.set_again"),
                    PrimaryAction = (() => {
                        ServiceManager.Services.GetService<IHotKetImpl>()!.RequestUserModify(RunHotKey.UUID);
                    })
                }.ToToastRequest());
            }
        }

        if (StopHotKey.IsEnabled)
        {
            if (ConfigManger.IsFirstRunSetupPending)
                hotKeys.RegisterDeferred(StopHotKey, _ => Stop());
            else if (!hotKeys.Register(StopHotKey, _ => Stop())) {
                
                ServiceManager.Services.GetService<IToastService>()!.Show(new DialogContent {
                    Title = Lang.Format("lang.kitopia.messages.unable_to_set_hotkey_value", StopHotKey.Name),
                    Content = Lang.Get("lang.kitopia.choose_another_hotkey_this_key_combination_is_already_in_use"),
                    CloseButtonText = Lang.Get("lang.kitopia.close"),
                    PrimaryButtonText = Lang.Get("lang.kitopia.set_again"),
                    PrimaryAction = (() => {
                        ServiceManager.Services.GetService<IHotKetImpl>()!.RequestUserModify(StopHotKey.UUID);
                    })
                }.ToToastRequest());
            }
        }
    }

    public void UnRegisterHotKey() {
        if (RunHotKey != null) {
            ServiceManager.Services.GetService<IHotKetImpl>()!.Remove(RunHotKey.UUID);
           
        }
        if (StopHotKey != null) {
            ServiceManager.Services.GetService<IHotKetImpl>()!.Remove(StopHotKey.UUID);
        }
    }

    private void AttachNodesCollection(ObservableCollection<ScenarioNodeBase> nodes) {
        nodes.CollectionChanged += NodesCollectionChanged;
        foreach (var node in nodes) AttachNode(node);
    }

    private void DetachNodesCollection(ObservableCollection<ScenarioNodeBase> nodes) {
        nodes.CollectionChanged -= NodesCollectionChanged;
        foreach (var node in nodes) DetachNode(node);
    }

    private void NodesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) {
        if (e.Action == NotifyCollectionChangedAction.Add && e.NewItems is not null)
            foreach (ScenarioNodeBase node in e.NewItems) AttachNode(node);
        else if (e.Action == NotifyCollectionChangedAction.Remove && e.OldItems is not null)
            foreach (ScenarioNodeBase node in e.OldItems) DetachNode(node);
        else if (e.Action == NotifyCollectionChangedAction.Replace) {
            if (e.OldItems is not null)
                foreach (ScenarioNodeBase node in e.OldItems) DetachNode(node);
            if (e.NewItems is not null)
                foreach (ScenarioNodeBase node in e.NewItems) AttachNode(node);
        }
        else if (e.Action == NotifyCollectionChangedAction.Reset) {
            foreach (var node in _attachedNodes.ToArray()) DetachNode(node);
            foreach (var node in Nodes) AttachNode(node);
        }

        WeakReferenceMessenger.Default.Send(new CustomScenarioChangeMsg {
            Type = 0, Name = nameof(Nodes), CustomScenario = this
        });
    }

    private void AttachNode(ScenarioNodeBase node) {
        if (!_attachedNodes.Add(node)) return;
        node.PropertyChanged -= CustomScenarioPropertyChangedEventHandler;
        node.PropertyChanged += CustomScenarioPropertyChangedEventHandler;
        if (node is not ScenarioMethodNode methodNode) return;

        foreach (var connectorItem in methodNode.Input) {
            connectorItem.PropertyChanged -= CustomScenarioPropertyChangedEventHandler;
            connectorItem.PropertyChanged += CustomScenarioPropertyChangedEventHandler;
            if (connectorItem.InputObjectHandler is not null)
                connectorItem.InputObject.PropertyChanged -= connectorItem.InputObjectHandler;
            connectorItem.InputObjectHandler = (_, change) => {
                // Only self-input values are persisted; connected inputs receive transient results.
                if (change.PropertyName == nameof(CustomScenarioValue.Value) && !connectorItem.InputObject.IsSelf) return;
                if (methodNode.ScenarioMethod?.Type is ScenarioMethodType.Expression or ScenarioMethodType.Record or ScenarioMethodType.DictionaryGet)
                    ScenarioGraph.InferTypes(this);
                WeakReferenceMessenger.Default.Send(new CustomScenarioChangeMsg {
                    Type = 0, Name = nameof(ConnectorItem.InputObject), ConnectorItem = connectorItem,
                    ScenarioMethodNode = connectorItem.Source as ScenarioMethodNode,
                    CustomScenario = this
                });
            };
            connectorItem.InputObject.PropertyChanged += connectorItem.InputObjectHandler;
        }
    }

    private void DetachNode(ScenarioNodeBase node) {
        _attachedNodes.Remove(node);
        node.PropertyChanged -= CustomScenarioPropertyChangedEventHandler;
        if (node is not ScenarioMethodNode methodNode) return;

        foreach (var connectorItem in methodNode.Input) {
            connectorItem.PropertyChanged -= CustomScenarioPropertyChangedEventHandler;
            if (connectorItem.InputObjectHandler is null) continue;
            connectorItem.InputObject.PropertyChanged -= connectorItem.InputObjectHandler;
            connectorItem.InputObjectHandler = null;
        }
    }


    private void CustomScenarioPropertyChangedEventHandler(object? s, PropertyChangedEventArgs e) {
        if (e.PropertyName is nameof(ScenarioNodeBase.BreakpointDisabled) or nameof(ConnectorItem.Preview) or nameof(ScenarioMethodNode.InvokeTime) or
            nameof(ScenarioMethodNode.HasAdvanced) or nameof(ConnectorItem.Anchor) or
            nameof(ScenarioNodeBase.Status) or nameof(ScenarioNodeBase.RunError) or nameof(ConnectorItem.IsNotUsed) or
            nameof(Icon) or nameof(IsRunning) or nameof(IsRemoteDebugging) or nameof(LastRun) or nameof(HasInit) or nameof(InitError) or
            nameof(InputValue) or nameof(IsHaveInputValue) or nameof(CanRunManually)) return;
        if (s is CustomScenario) {
            WeakReferenceMessenger.Default.Send(new CustomScenarioChangeMsg
                { Type = 1, Name = e.PropertyName ?? string.Empty, CustomScenario = this });
        }
        else if (s is ScenarioMethodNode methodNode) {
            WeakReferenceMessenger.Default.Send(new CustomScenarioChangeMsg
                { Type = 0, Name = e.PropertyName ?? string.Empty, ScenarioMethodNode = methodNode, CustomScenario = this });
        }
        else if (s is ConnectorItem connectorItem) {
            WeakReferenceMessenger.Default.Send(new CustomScenarioChangeMsg {
                Type = 0, Name = e.PropertyName ?? string.Empty, ConnectorItem = connectorItem,
                ScenarioMethodNode = connectorItem.Source as ScenarioMethodNode, CustomScenario = this
            });
        }
    }

    public async ValueTask DisposeAsync() {
        Task? runTask;
        lock (_runGate) {
            if (_disposed) return;
            _disposed = true;
            if (IsRunning) _cancellationTokenSource.Cancel();
            runTask = _runTask;
        }

        try {
            if (runTask is not null) await runTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) {
            Logger.Warning(exception, "释放情景 {Name} 时其运行任务失败", Name);
        }
        finally {
            _cancellationTokenSource.Dispose();
            DetachNodesCollection(Nodes);
            PropertyChanged -= CustomScenarioPropertyChangedEventHandler;
            WeakReferenceMessenger.Default.UnregisterAll(this);
        }
    }

    public void Dispose() {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    partial void OnTickIntervalSecondChanged(double? value) {
        if (value is null) TickIntervalSecond = 0.1;
    }


    private void RunFromHotKey(HotKeyModel _)
    {
        var inputs = ScenarioRunInputs.FromHotKey(ServiceManager.Services?.GetService<IDesktopControl>());
        lock (_runGate)
        {
            if (_disposed || _runTask is { IsCompleted: false } || IsRunning || !VerifyGraph() || IsHaveInputValue) return;
            StartRun(inputs, false, CancellationToken.None, false);
        }
    }

    internal static void PublishTriggerContext(ScenarioMethodNode node,
        ObservableDictionary<string, CustomScenarioValue> inputValues)
    {
        var context = inputValues as ScenarioRunInputs;
        var output = node.Output;
        output[1].InputObject.Value = context?.TriggerKind ?? "";
        output[2].InputObject.Value = context?.Path ?? "";
        output[3].InputObject.Value = Path.GetDirectoryName(context?.Path) ?? "";
        output[4].InputObject.Value = context?.Change?.ToString() ?? "";
        output[5].InputObject.Value = context?.TriggerTime?.ToLocalTime().ToString("O") ?? "";
        output[6].InputObject.Value = context?.ProcessName ?? "";
        output[7].InputObject.Value = context?.Pid ?? 0;
        output[8].InputObject.Value = context?.Executable ?? "";
        output[9].InputObject.Value = context?.ScheduledTime?.ToLocalTime().ToString("O") ?? "";
        output[10].InputObject.Value = context?.Window ?? (nint)0;
        output[11].InputObject.Value = context?.Mouse.X ?? 0;
        output[12].InputObject.Value = context?.Mouse.Y ?? 0;
    }

    internal void CommitTriggers(DateTimeOffset now)
    {
        lock (_runGate)
        {
            _savedTriggers = [.. AutoTriggers];
            _savedSchedulesEnabled = SchedulesEnabled;
            _schedules = _savedTriggers.Select(trigger => ScenarioSchedule.TryParse(trigger, out var rule) ? rule : null)
                .OfType<ScenarioSchedule>().ToArray();
            _lastCheckedMinute = Math.Max(_lastCheckedMinute, now.UtcTicks / TimeSpan.TicksPerMinute);
        }
    }

    internal Task? RunScheduled(DateTimeOffset now)
    {
        lock (_runGate)
        {
            var minute = now.UtcTicks / TimeSpan.TicksPerMinute;
            if (_disposed || _schedules.Length == 0 || minute <= _lastCheckedMinute) return null;
            // Consume even skipped minutes. A late timer never replays a backlog.
            _lastCheckedMinute = minute;
            if (!_savedSchedulesEnabled || !HasInit || IsRunning || _runTask is { IsCompleted: false } ||
                IsHaveInputValue) return null;
            var boundary = new DateTimeOffset(minute * TimeSpan.TicksPerMinute, TimeSpan.Zero);
            if (!_schedules.Any(rule => rule.Next(boundary.AddMinutes(-1), 1).Contains(boundary)) ||
                // The editor can mutate the live graph before committing it.
                ServiceManager.Services?.GetService<ITaskEditorOpenService>()?.IsEditing(this, modifiedOnly: true) == true ||
                ScenarioGraphEditing.Validate(this, _savedTriggers!).Count != 0 || !VerifyDependencies()) return null;
            return StartRun(new ScenarioRunInputs
            {
                TriggerKind = "schedule", TriggerTime = now, ScheduledTime = boundary
            }, false, CancellationToken.None, false);
        }
    }

    internal Task? RunExternal(string trigger, ScenarioRunInputs? inputs = null)
    {
        lock (_runGate)
        {
            if (_disposed || !HasInit || IsRunning || _runTask is { IsCompleted: false } || IsHaveInputValue ||
                _savedTriggers?.Contains(trigger) != true || !ScenarioExternalTrigger.IsReserved(trigger) ||
                ServiceManager.Services?.GetService<ITaskEditorOpenService>()?.IsEditing(this, modifiedOnly: true) == true ||
                ScenarioGraphEditing.Validate(this, _savedTriggers).Count != 0 || !VerifyDependencies()) return null;
            return StartRun(inputs ?? new ScenarioRunInputs(), false, CancellationToken.None, false);
        }
    }

    private void SaveRuntimeChanges()
    {
        if (_disposed || _savedTriggers == null || _savedSchedulesEnabled != SchedulesEnabled ||
            !_savedTriggers.SequenceEqual(AutoTriggers)) return;
        // The live graph can contain unsaved edits. Never wait for the UI while holding _runGate.
        if ((_schedules.Length != 0 || _savedTriggers.Any(ScenarioExternalTrigger.IsReserved)) &&
            ServiceManager.Services?.GetService<ITaskEditorOpenService>() is { } editor &&
            (!Avalonia.Threading.Dispatcher.UIThread.CheckAccess() || editor.IsEditing(this))) return;
        CustomScenarioManger.Save(this);
    }

    public void Run(bool realTime = false, bool onExit = false, params object[] inputValues) {
        lock (_runGate) {
            if (_disposed || _runTask is { IsCompleted: false } || IsRunning) return;
            if (!VerifyGraph()) return;
            if (realTime) return;
            if (!TryCreateRunInputs(inputValues, out var inputs)) {
                Logger.Warning("情景 {Name} 的输入数量或类型不匹配", Name);
                return;
            }

            StartRun(inputs, onExit, CancellationToken.None, false);
        }
    }

    public Task RunAsync(IReadOnlyDictionary<string, object?>? inputValues = null,
        CancellationToken cancellationToken = default) {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_runGate) {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_runTask is { IsCompleted: false } || IsRunning)
                throw new InvalidOperationException($"情景 '{Name}' 已在运行中。");
            if (!VerifyGraph())
                throw new InvalidOperationException(InitError ?? $"情景 '{Name}' 无法执行。");

            var runValues = IsHaveInputValue
                ? InputValue.Select(pair => inputValues is not null && inputValues.TryGetValue(pair.Key, out var value)
                    ? value
                    : throw new ArgumentException($"情景缺少输入 '{pair.Key}'。", nameof(inputValues))).ToArray()
                : Array.Empty<object?>();
            if (!TryCreateRunInputs(runValues, out var inputs))
                throw new ArgumentException("情景输入数量或类型不匹配。", nameof(inputValues));

            if (inputValues?.GetValueOrDefault(ScenarioRunInputs.ResultCallbackKey) is Action<string> callback)
                ((ScenarioRunInputs)inputs).ReturnResult = callback;
            return StartRun(inputs, false, cancellationToken, true);
        }
    }

    private Task StartRun(ObservableDictionary<string, CustomScenarioValue> inputs, bool onExit,
        CancellationToken cancellationToken, bool propagateErrors) {
        if (inputs is ScenarioRunInputs runInputs) runInputs.ScenarioId = Uuid;
        foreach (var node in Nodes) node.ResetData();
        LastRun = DateTime.Now;
        SaveRuntimeChanges();
        _cancellationTokenSource.Dispose();
        _cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var cancellation = _cancellationTokenSource;
        IsRunning = true;
        return _runTask = Task.Run(() => RunCoreAsync(inputs, onExit, cancellation, propagateErrors));
    }

    internal bool IsLatestRun(Task run)
    {
        lock (_runGate) return ReferenceEquals(_runTask, run);
    }

    private bool VerifyDependencies()
    {
        var result = ScenarioDependencies.Check(this);
        if (result.IsCompatible) return true;
        HasInit = false;
        InitError = result.Message;
        return false;
    }

    internal bool VerifyGraph() {
        string? error = null;
        foreach (var trigger in AutoTriggers) {
            if (CustomScenarioGlobe.IsValidTrigger(trigger)) continue;
            error = ScenarioSchedule.IsReserved(trigger)
                ? $"无效的定时规则：{trigger}"
                : ScenarioExternalTrigger.IsReserved(trigger) ? $"无效的外部触发器：{trigger}" : $"触发器未找到：{trigger}";
            break;
        }

        if (Nodes.Count < 2 || ScenarioGraph.HasCycle(Connections)) {
            HasInit = false;
            InitError = error ?? (Nodes.Count < 2 ? "情景缺少开始或 Tick 节点" : "情景连接存在循环");
            foreach (var node in Nodes) node.Status = NodeStatus.Error;
            return false;
        }

        ScenarioGraph.InferTypes(this);
        if (error == null && Connections.Any(edge => edge.Source.EffectiveType != edge.Source.InputObject.SerializeType &&
            !ScenarioGraph.CanConnect(edge.Source, edge.Target))) error = Lang.Get("lang.kitopia.type_mismatch");
        // Keep the first graph diagnostic while refreshing input errors on every usable graph.
        if (error is null && GetIterationOwners() is null)
            error = Lang.Get("lang.kitopia.nodes.for_each.scope");
        if (error is null && Functions() == null) error = Lang.Get("lang.kitopia.flow.functionScope");
        if (error is null && !VerifyDependencies()) error = InitError;
        foreach (var node in Nodes)
        {
            if (!node.IsUsed(Connections))
            {
                node.Status = NodeStatus.Unverified;
                node.RunError = null;
            }
            else
            {
                node.Status = node.InputDataIsEnough(Connections)
                    ? NodeStatus.PreliminaryVerified
                    : NodeStatus.Error;
            }

            if (node.Status == NodeStatus.Error)
                error ??= $"{Lang.Get(node.Title ?? "")} · {node.RunError ?? Lang.Get("lang.kitopia.nodes.invalid")}";
        }
        InitError = error;
        HasInit = error is null;
        return HasInit;
    }

    internal bool TryCreateRunInputs(object?[] values,
        out ObservableDictionary<string, CustomScenarioValue> inputs) {
        inputs = new ScenarioRunInputs();
        if (!IsHaveInputValue) return values.Length == 0;
        if (values.Length != InputValue.Count) return false;

        var index = 0;
        foreach (var (name, definition) in InputValue) {
            var value = values[index++];
            if (value is CustomScenarioValue oldValue && definition.SerializeType != typeof(CustomScenarioValue))
                value = oldValue.Value;

            var type = definition.SerializeType;
            if (type == typeof(string[]) && value is IReadOnlyList<string> paths && value is not string[])
                value = paths.ToArray();

            if ((value is null && type.IsValueType && Nullable.GetUnderlyingType(type) is null) ||
                (value is not null && !type.IsInstanceOfType(value)))
                return false;

            inputs.Add(name, new CustomScenarioValue(type, value!));
        }

        return true;
    }

    public void Stop(bool inTickError = false) {
        lock (_runGate) {
            if (!IsRunning) return;
            _cancellationTokenSource.Cancel();
        }

        if (inTickError) {
            ((IToastService)ServiceManager.Services.GetService(typeof(IToastService))!)
                .Show(Lang.Get("lang.kitopia.scenarios"), Lang.Format("lang.kitopia.messages.scenario_value_stopped_due_to_an_error", Name));
            Logger.Debug("情景 {Name} 由于错误被停止", Name);
        }
        else {
            ((IToastService)ServiceManager.Services.GetService(typeof(IToastService))!)
                .Show(Lang.Get("lang.kitopia.scenarios"), Lang.Format("lang.kitopia.messages.scenario_value_stopped_by_the_user", Name));
            Logger.Debug("情景 {Name} 被用户停止", Name);
        }
    }

    private async Task RunCoreAsync(ObservableDictionary<string, CustomScenarioValue> inputs,
        bool onExit, CancellationTokenSource cancellation, bool propagateErrors) {
        var token = cancellation.Token;
        try {
            var initialized = await ExecutePhaseAsync(Nodes[0], inputs, token);
            if (!onExit && !Exited(initialized) && ScenarioGraph.GetFlowSuccessors(Nodes[1], Connections).Any()) {
                ((IToastService)ServiceManager.Services.GetService(typeof(IToastService))!).Show(Lang.Get("lang.kitopia.scenarios"),
                    $"情景'{Name}'进入Tick");
                using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(0.1, TickIntervalSecond ?? 0.1)));
                do {
                    token.ThrowIfCancellationRequested();
                    if (Exited(await ExecutePhaseAsync(Nodes[1], inputs, token, initialized))) break;
                    ReleaseRunImages(initialized);
                } while (await timer.WaitForNextTickAsync(token));
            }

            token.ThrowIfCancellationRequested();
            ((IToastService)ServiceManager.Services.GetService(typeof(IToastService))!).Show(Lang.Get("lang.kitopia.scenarios"),
                Lang.Format("lang.kitopia.messages.scenario_value_completed", Name));
            Logger.Debug("情景运行完成:{Name}", Name);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) {
            if (propagateErrors) throw;
        }
        catch (Exception e) {
            Logger.Error(e, "情景运行失败:{Name}", Name);
            ((IToastService)ServiceManager.Services.GetService(typeof(IToastService))!).Show(Lang.Get("lang.kitopia.scenarios"),
                Lang.Format("lang.kitopia.messages.scenario_value_failed_value", Name, e.InnerException?.Message ?? e.Message));
            if (propagateErrors) throw;
        }
        finally {
            try { ReleaseRunImages(null); }
            finally {
                lock (_runGate) {
                    IsRunning = false;
                    cancellation.Dispose();
                }
            }
        }
    }

    private void ReleaseRunImages(IReadOnlySet<ScenarioNodeBase>? initialized) {
        if (_runImages.Count == 0) return;
        // Tick phases can still consume initialization outputs and values kept across ticks.
        HashSet<Mat>? retained = initialized is null ? null : new(ReferenceEqualityComparer.Instance);
        if (initialized is not null)
            foreach (var node in initialized.OfType<ScenarioMethodNode>())
                foreach (var output in node.Output)
                    retained!.UnionWith(ScenarioData.Images(output.RuntimeValue));

        foreach (var variable in Values.Values.Concat(TempValue.Values)) {
            var images = ScenarioData.Images(variable.Value);
            if (retained != null) retained.UnionWith(images);
            else if (images.Any(_runImages.Contains)) variable.Value = null;
        }

        _runImages.RemoveWhere(image => {
            if (retained?.Contains(image) == true) return false;
            image.Dispose();
            return true;
        });
    }

    internal HashSet<ScenarioNodeBase> ExecutePhase(ScenarioNodeBase start,
        ObservableDictionary<string, CustomScenarioValue> inputs, CancellationToken token,
        IReadOnlySet<ScenarioNodeBase>? available = null) {
        return ExecutePhaseAsync(start, inputs, token, available).GetAwaiter().GetResult();
    }

    internal async Task<HashSet<ScenarioNodeBase>> ExecutePhaseAsync(ScenarioNodeBase start,
        ObservableDictionary<string, CustomScenarioValue> inputs, CancellationToken token,
        IReadOnlySet<ScenarioNodeBase>? available = null) {
        if (ScenarioGraph.HasCycle(Connections))
            throw new InvalidOperationException("情景连接存在循环");

        var owners = GetIterationOwners() ??
            throw new InvalidOperationException(Lang.Get("lang.kitopia.nodes.for_each.scope"));
        var config = ConfigManger.Config;
        var functions = Functions() ?? throw new InvalidOperationException(Lang.Get("lang.kitopia.flow.functionScope"));
        var phase = new ExecutionPhase(owners, this, functions, Math.Max(1, config?.scenarioIterationQuota ?? KitopiaConfig.DefaultScenarioIterationQuota));
        if (functions.Count == 0 && Debugger == null && !Nodes.OfType<ScenarioMethodNode>().Any(node => node.ScenarioMethod?.HasBody == true))
            return await ExecuteBranchAsync(start, inputs, token, available, phase, null);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(
            config?.scenarioPhaseTimeoutSeconds ?? KitopiaConfig.DefaultScenarioTimeoutSeconds, 1, 86400)));
        try
        {
            var result = await ExecuteBranchAsync(start, inputs, deadline.Token, available, phase, null);
            deadline.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !token.IsCancellationRequested)
        {
            throw new ScenarioLimitException(Lang.Get("lang.kitopia.flow.deadlineExceeded"));
        }
    }

    private async Task<HashSet<ScenarioNodeBase>> ExecuteBranchAsync(ScenarioNodeBase start,
        ObservableDictionary<string, CustomScenarioValue> inputs, CancellationToken token,
        IReadOnlySet<ScenarioNodeBase>? available, ExecutionPhase phase,
        ScenarioMethodNode? iteration, HashSet<ScenarioNodeBase>? members = null) {
        var owners = phase.Owners;
        var executed = members ?? new HashSet<ScenarioNodeBase>();
        var pending = new Queue<ScenarioNodeBase>();
        var scheduled = new HashSet<ScenarioNodeBase> { start };
        var expanded = new HashSet<ScenarioNodeBase>();
        // Only work scheduled by the selected handler delays its finally branch. A sibling
        // can itself be waiting for a value produced by finally.
        ILookup<ScenarioNodeBase, ConnectionItem>? outgoing = null;
        var continuations = new List<(ScenarioNodeBase Next, HashSet<ScenarioNodeBase> Handler, HashSet<ScenarioNodeBase> After)>();
        var deferred = 0;
        if (iteration is null) pending.Enqueue(start);
        else EnqueueSuccessors(iteration);

        void EnqueueSuccessors(ScenarioNodeBase completed)
        {
            if (!expanded.Add(completed)) return;

            var cleanupPort = completed is ScenarioMethodNode { ScenarioMethod.Type: ScenarioMethodType.Try } attempt &&
                attempt != iteration ? attempt.Output[^1] : null;
            var continuation = cleanupPort?.GetSourceOrNextPointItems(Connections, false).FirstOrDefault();
            if (continuation != null && owners.GetValueOrDefault(continuation) == iteration &&
                !executed.Contains(continuation) && scheduled.Add(continuation))
            {
                foreach (var (_, handler, after) in continuations)
                    if (handler.Contains(completed) && !after.Contains(continuation)) handler.Add(continuation);
                outgoing ??= Connections.ToLookup(edge => edge.Source.Source);
                continuations.Add((continuation, [completed], Descendants([cleanupPort!], outgoing)));
            }

            void Schedule(ScenarioNodeBase next, bool flow)
            {
                if (owners.GetValueOrDefault(next) != iteration || executed.Contains(next) || !scheduled.Add(next)) return;
                // A join consuming both branches needs finally's value; finally must not wait for it.
                foreach (var (cleanup, handler, after) in continuations)
                    if ((flow || cleanup != continuation) && handler.Contains(completed) && !after.Contains(next))
                        handler.Add(next);
                pending.Enqueue(next);
            }
            foreach (var next in ScenarioGraph.GetFlowSuccessors(completed, Connections)) Schedule(next, true);
            foreach (var next in ScenarioGraph.GetDataSuccessors(completed, Connections))
                if (!ScenarioGraph.HasFlowInput(next, Connections)) Schedule(next, false);

            for (var i = continuations.Count - 1; i >= 0; i--)
            {
                var (next, handler, _) = continuations[i];
                if (!handler.Remove(completed) || handler.Count != 0) continue;
                continuations.RemoveAt(i);
                pending.Enqueue(next);
            }
        }

        while (pending.Count > 0) {
            token.ThrowIfCancellationRequested();
            var node = pending.Dequeue();
            if (executed.Contains(node)) continue;

            var result = await TryInvokeNodeAsync(node, inputs, executed, available, true, token, phase);
            if (result is null) {
                pending.Enqueue(node);
                if (++deferred >= pending.Count) {
                    node.Status = NodeStatus.Error;
                    throw new InvalidOperationException($"节点 '{node.Title}' 的输入依赖未执行");
                }
                continue;
            }

            deferred = 0;
            if (result == false)
                throw new InvalidOperationException($"节点 '{node.Title}' 缺少输入或执行失败");

            if (node is ScenarioMethodNode { ScenarioMethod.Type: ScenarioMethodType.Break or ScenarioMethodType.Continue
                    or ScenarioMethodType.Stop or ScenarioMethodType.Return or ScenarioMethodType.FunctionReturn } ||
                node is ScenarioMethodNode { ScenarioMethod.HasBody: true } && Exited(executed)) break;
            foreach (var completed in executed) EnqueueSuccessors(completed);
            if (available?.Contains(node) == true) EnqueueSuccessors(node);
        }

        return executed;
    }

    private async Task<bool?> TryInvokeNodeAsync(ScenarioNodeBase node,
        ObservableDictionary<string, CustomScenarioValue> inputs,
        HashSet<ScenarioNodeBase> executed,
        IReadOnlySet<ScenarioNodeBase>? available, bool allowFlowNode, CancellationToken token,
        ExecutionPhase phase) {
        var owners = phase.Owners;
        if (executed.Contains(node) || available?.Contains(node) == true)
            return true;
        if (!allowFlowNode && ScenarioGraph.HasFlowInput(node, Connections))
            return null;
        if (!node.InputDataIsEnough(Connections)) {
            node.Status = NodeStatus.Error;
            return false;
        }

        var dependencies = ScenarioGraph.GetDataDependencies(node, Connections).Distinct().ToArray();
        foreach (var source in dependencies) {
            if (node is ScenarioMethodNode { ScenarioMethod.Type: ScenarioMethodType.While or ScenarioMethodType.WaitUntil } polling &&
                Connections.Any(edge => edge.Target == polling.Input[1] && edge.Source.Source == source)) continue;
            if (executed.Contains(source) || available?.Contains(source) == true) continue;
            var result = await TryInvokeNodeAsync(source, inputs, executed, available, false, token, phase)
                .ConfigureAwait(false);
            if (result is null || result == false) return result;
        }

        // Defer the whole loop before any body side effects if another flow branch supplies its data.
        if (node is ScenarioMethodNode { ScenarioMethod.HasBody: true } pendingLoop &&
            !(pendingLoop.ScenarioMethod.Type == ScenarioMethodType.ForEach &&
              pendingLoop.Input[1].RuntimeValue is System.Collections.ICollection { Count: 0 }))
        {
            var visited = new HashSet<ScenarioNodeBase>();
            var reached = new HashSet<ScenarioNodeBase>();
            bool CanStillRun(ScenarioNodeBase target)
            {
                if (!reached.Add(target)) return false;
                if (!ScenarioGraph.HasFlowInput(target, Connections)) return true;
                // A completed condition selects its outgoing flow. An undecided one can still take either path.
                return Connections.Any(edge => edge.Target.Source == target &&
                    edge.Source.InputObject.SerializeType == typeof(NodeConnectorClass) &&
                    (executed.Contains(edge.Source.Source) || available?.Contains(edge.Source.Source) == true
                        ? !edge.Source.IsNotUsed
                        : CanStillRun(edge.Source.Source)));
            }
            bool Waiting(ScenarioNodeBase source)
            {
                if (source == pendingLoop || executed.Contains(source) || available?.Contains(source) == true ||
                    !visited.Add(source)) return false;
                return ScenarioGraph.HasFlowInput(source, Connections)
                    ? CanStillRun(source)
                    : ScenarioGraph.GetDataDependencies(source, Connections).Any(Waiting);
            }
            bool InBody(ScenarioNodeBase member)
            {
                while (owners.TryGetValue(member, out var owner))
                {
                    if (owner == pendingLoop) return true;
                    member = owner;
                }
                return false;
            }
            if (Connections.Any(edge => InBody(edge.Target.Source) && !InBody(edge.Source.Source) &&
                    Waiting(edge.Source.Source))) return null;
        }

        token.ThrowIfCancellationRequested();
        var debugger = phase.Program.Debugger;
        var inspectResult = debugger != null &&
            await debugger.PauseAtNodeAsync(node, this, token, inputs).ConfigureAwait(false);
        object? previous = null;
        if (debugger != null && node is ScenarioMethodNode { ScenarioMethod: { } write } &&
            write.Type is ScenarioMethodType.VariableSet or ScenarioMethodType.TempVariableSet)
        {
            var variables = write.Type == ScenarioMethodType.VariableSet ? Values : TempValue;
            if (variables.TryGetValue(write.ValueName, out var variable)) previous = variable.Value;
        }
        token.ThrowIfCancellationRequested();
        node.Status = NodeStatus.Running;
        try {
            if (node is ScenarioMethodNode { ScenarioMethod.Type: ScenarioMethodType.Function or ScenarioMethodType.Call
                or ScenarioMethodType.FunctionReturn or ScenarioMethodType.ParallelCall or ScenarioMethodType.Map } function) {
                await InvokeFunctionNodeAsync(function, phase, inputs, token).ConfigureAwait(false);
            }
            else if (node is ScenarioMethodNode { ScenarioMethod.HasBody: true } loop) {
                await ExecuteScopeAsync(loop, inputs, token, executed, available, phase).ConfigureAwait(false);
            }
            else if (!await node.InvokeAsync(token, Connections, Values, TempValue, inputs).ConfigureAwait(false)) {
                node.Status = NodeStatus.Error;
                node.RunError ??= Lang.Get("lang.kitopia.nodes.invalid");
                return false;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) {
            node.Status = NodeStatus.Unverified;
            throw;
        }
        catch (Exception exception) {
            node.Status = NodeStatus.Error;
            node.RunError = exception.GetBaseException().Message;
            throw;
        }
        finally {
            // New image results transfer to the run; entry images and pass-through results are borrowed.
            if ((IsRunning || phase.Root != null) && node is ScenarioMethodNode { ScenarioMethod.Type: ScenarioMethodType.PluginMethod } method)
            {
                HashSet<Mat>? borrowed = null;
                foreach (var output in method.Output)
                foreach (var image in ScenarioData.Images(output.RuntimeValue))
                {
                    borrowed ??= new HashSet<Mat>(method.Input.SelectMany(port => ScenarioData.Images(port.RuntimeValue)),
                        ReferenceEqualityComparer.Instance);
                    if (!borrowed.Contains(image)) _runImages.Add(image);
                }
            }
        }

        node.Status = NodeStatus.Verified;
        executed.Add(node);
        debugger?.RecordCompletion(this, node, previous);
        if (inspectResult)
            await debugger!.PauseAtNodeAsync(node, this, token, inputs, completed: true, previous: previous).ConfigureAwait(false);
        return true;
    }

    public bool IsUseThePlugin(string plugStr) {
        var pluginManger = ServiceManager.Services.GetService<IPluginManger>()!;

        return Dependencies.ContainsKey(plugStr) ||
               AutoTriggers.Any(trigger => CustomScenarioGlobe.Triggers.TryGetValue(trigger, out var info) &&
                   info.PluginInfo == plugStr) ||
               Nodes.Any(e => e.IsUseThePlugin(plugStr)) ||
               InputValue.Any<KeyValuePair<string, CustomScenarioValue>>(e =>
                   pluginManger.IsTypeFromThePlugin(e.Value.SerializeType, plugStr) ||
                   pluginManger.IsTypeFromThePlugin(e.Value.ShowType, plugStr)) ||
               TempValue.Any<KeyValuePair<string, CustomScenarioValue>>(e =>
                   pluginManger.IsTypeFromThePlugin(e.Value.SerializeType, plugStr) ||
                   pluginManger.IsTypeFromThePlugin(e.Value.ShowType, plugStr)) ||
               Values.Any<KeyValuePair<string, CustomScenarioValue>>(e =>
                   pluginManger.IsTypeFromThePlugin(e.Value.SerializeType, plugStr) ||
                   pluginManger.IsTypeFromThePlugin(e.Value.ShowType, plugStr));
    }

    public void OnDeserialized() //反序列化时hotkeys的默认值会被添加,需要先清空
    {
        PropertyChanged -= CustomScenarioPropertyChangedEventHandler;
        PropertyChanged += CustomScenarioPropertyChangedEventHandler;
        DetachNodesCollection(Nodes);
        AttachNodesCollection(Nodes);
        ScenarioGraph.InferTypes(this);
    }
}
