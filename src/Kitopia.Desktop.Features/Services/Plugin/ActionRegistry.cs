using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Kitopia.Desktop.Features.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using OpenCvSharp;
using PluginCore;
using Bitmap = Avalonia.Media.Imaging.Bitmap;
using Scenario = Kitopia.Desktop.Features.CustomScenario.CustomScenario;

namespace Kitopia.Desktop.Features.Services.Plugin;

public sealed class ActionRegistry(IServiceProvider services) : IActionRegistry
{
    private readonly ConcurrentDictionary<string, Registration> _actions = new(StringComparer.Ordinal);
    private static readonly AsyncLocal<ActionScope?> CurrentAction = new();
    internal static bool IsExecutingPluginAction => CurrentAction.Value?.Active == true;

    public event EventHandler? ActionsChanged;

    public IReadOnlyList<IAction> GetActions(ActionSurface surface = ActionSurface.None) =>
        GetOrderedActions(surface).Select(item => item.Entry.Published).ToArray();

    internal static Type ImplementationType(IAction action) =>
        action is Registration entry ? entry.Action.GetType() : action.GetType();

    private IEnumerable<(Registration Entry, ActionDefinition Definition)> GetOrderedActions(ActionSurface surface)
    {
        // Definitions can change (notably scenario inputs and surfaces). Read once per query,
        // never holding a plugin lease across sorting, another getter or the caller's work.
        var matches = new List<(Registration Entry, ActionDefinition Definition)>();
        foreach (var entry in _actions.Values)
        {
            if (entry.ReadDefinition() is not { } definition) continue;
            if (surface == ActionSurface.None || (definition.Surfaces & surface) != 0)
                matches.Add((entry, definition));
        }
        return matches.OrderBy(item => item.Definition.Order)
            .ThenBy(item => item.Definition.Name, StringComparer.Ordinal)
            .Where(item => item.Entry.Calls?.IsStopping != true &&
                           _actions.TryGetValue(item.Definition.Id, out var current) && ReferenceEquals(current, item.Entry));
    }

    public IAction? Find(string actionId) =>
        _actions.TryGetValue(actionId, out var entry) && (entry.Calls is null || entry.ReadDefinition() is not null)
            ? entry.Published : null;

    internal static IEnumerable<(IAction Action, ActionDefinition Definition, ActionSuggestion Suggestion)>
        GetSearchSuggestions(IActionRegistry registry, ActionContext context, CancellationToken cancellationToken = default)
    {
        if (registry is not ActionRegistry host)
        {
            foreach (var action in registry.GetActions(ActionSurface.Search))
            {
                var definition = action.Definition;
                foreach (var suggestion in action.GetSuggestions(context))
                    yield return (action, definition, suggestion);
            }
            yield break;
        }

        foreach (var (entry, definition) in host.GetOrderedActions(ActionSurface.Search))
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var suggestion in entry.GetSuggestions(context, cancellationToken))
                yield return (entry.Action, definition, suggestion);
        }
    }

    public IDisposable Register(IAction action) => Register(action, null);

    internal IDisposable Register(IAction action, PluginCalls? calls)
    {
        ArgumentNullException.ThrowIfNull(action);
        Registration registration;
        using (var call = calls?.Enter())
        {
            using var scope = calls is null ? null : new ActionScope();
            var definition = action.Definition ?? throw new ArgumentException("Action definition is required.", nameof(action));
            ArgumentException.ThrowIfNullOrWhiteSpace(definition.Id);
            ArgumentException.ThrowIfNullOrWhiteSpace(definition.Name);
            if (calls is not null) definition = SnapshotPluginDefinition(definition);
            registration = new Registration(this, definition, action, calls);
            if (!_actions.TryAdd(definition.Id, registration))
                throw new InvalidOperationException($"An action with ID '{definition.Id}' is already registered.");
        }
        NotifyChanged();
        return registration;
    }

    // Inputs can be a plugin-defined collection. Materialize it while the caller owns the lease.
    private static ActionDefinition SnapshotPluginDefinition(ActionDefinition definition) =>
        definition.Inputs is ActionInputDefinition[] { Length: 0 } ? definition : new ActionDefinition
        {
            Id = definition.Id, Name = definition.Name, Description = definition.Description,
            Category = definition.Category, IconSymbol = definition.IconSymbol, Order = definition.Order,
            Surfaces = definition.Surfaces, Inputs = definition.Inputs.ToArray()
        };

    private void NotifyChanged()
    {
        foreach (var handler in Delegate.EnumerateInvocationList(ActionsChanged))
        {
            try { handler(this, EventArgs.Empty); }
            catch (Exception exception) { LogManager.Logger.Error(exception, "动作列表变更通知失败"); }
        }
    }

    public bool Unregister(string actionId)
    {
        if (!_actions.TryRemove(actionId, out var registration)) return false;
        registration.Dispose();
        NotifyChanged();
        return true;
    }

    public ValueTask ExecuteAsync(string actionId, ActionContext context, CancellationToken cancellationToken = default) =>
        ExecuteAsync(actionId, context, cancellationToken, manualScenario: null);

    internal ValueTask RunScenarioManuallyAsync(Scenario scenario, CancellationToken cancellationToken,
        Func<IReadOnlyDictionary<string, object?>, Task>? run = null) =>
        ExecuteAsync(scenario.Definition.Id, new ActionContext(ActionOrigin.Home), cancellationToken, scenario, run);

    private async ValueTask ExecuteAsync(
        string actionId,
        ActionContext context,
        CancellationToken cancellationToken,
        Scenario? manualScenario,
        Func<IReadOnlyDictionary<string, object?>, Task>? run = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        if (!_actions.TryGetValue(actionId, out var entry))
            throw new KeyNotFoundException($"Action '{actionId}' is not registered.");
        using var call = entry.Calls?.Enter();
        using var linked = entry.Calls is { } calls
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, calls.Stopping) : null;
        using var scope = linked is null ? null : new ActionScope();
        if (linked is not null) cancellationToken = linked.Token;
        var action = entry.Action;

        var allowedSurfaces = context.Origin switch
        {
            ActionOrigin.Home => ActionSurface.Home,
            ActionOrigin.Search => ActionSurface.Search,
            ActionOrigin.QuickMenu => ActionSurface.QuickMenu,
            ActionOrigin.Explorer => ActionSurface.Explorer,
            ActionOrigin.Scenario => ActionSurface.Scenario,
            ActionOrigin.ScreenCapture => ActionSurface.ScreenCapture,
            ActionOrigin.HotKey => ActionSurface.Home | ActionSurface.Search,
            ActionOrigin.Startup => ActionSurface.Explorer,
            _ => ActionSurface.None
        };
        var definition = action.Definition;
        if (manualScenario is not null ? !ReferenceEquals(action, manualScenario) || !manualScenario.CanRunManually :
            (definition.Surfaces & allowedSurfaces) == 0)
            throw new InvalidOperationException($"Action '{actionId}' is not available from {context.Origin}.");

        if (action is Scenario scenario)
            context = scenario.BindSurfaceInputs(context);

        var availability = action.GetAvailability(context);
        if (!availability.IsAvailable)
            throw new InvalidOperationException(availability.Reason ?? $"Action '{actionId}' is not available.");

        var values = new Dictionary<string, object?>(context.Values);
        List<Mat>? ownedImages = null;
        ScreenCaptureResult? sharedCapture = null;
        var autoCreatedInputs = (action as Scenario)?.AutoCreatedInputNames;
        try
        {
            foreach (var input in definition.Inputs)
            {
                values.TryGetValue(input.Name, out var value);
                if (value is not null && !IsValid(input, value))
                    throw new ArgumentException($"Action '{actionId}' input '{input.Name}' has an invalid type or count.");
                if (IsPresent(input, value)) continue;

                if (input.RequestIfMissing && context.Origin is ActionOrigin.Home or ActionOrigin.Search or ActionOrigin.HotKey)
                {
                    if (input.Type == ActionInputType.Files)
                    {
                        var files = await Dispatcher.UIThread.InvokeAsync(() =>
                            services.GetRequiredService<IFeatureFilePicker>().PickFilesAsync(
                                definition.Name, input.Multiple, cancellationToken));
                        value = files;
                    }
                    else if (input.Type is ActionInputType.ScreenCapture or ActionInputType.Image)
                    {
                        var shareCapture = autoCreatedInputs?.Contains(input.Name) == true;
                        var capture = shareCapture ? sharedCapture : null;
                        if (capture is null)
                        {
                            capture = await Dispatcher.UIThread.InvokeAsync(() =>
                                services.GetRequiredService<IScreenCaptureWindow>()
                                    .RequestUserSelectScreenBytesAsync(cancellationToken));
                            if (capture.Value.Source is { } image) (ownedImages ??= []).Add(image);
                            if (shareCapture) sharedCapture = capture;
                        }
                        value = input.Type == ActionInputType.Image ? capture.Value.Source : capture.Value;
                    }
                    values[input.Name] = value;
                    if (!IsPresent(input, value)) throw new OperationCanceledException(cancellationToken);
                }
                if (input.Required && !IsPresent(input, value))
                    throw new ArgumentException($"Action '{actionId}' is missing required input '{input.Name}'.");
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (!_actions.TryGetValue(actionId, out var current) || !ReferenceEquals(current, entry))
                throw new InvalidOperationException($"Action '{actionId}' was unregistered while collecting input.");
            if (run != null) await run(values);
            else await action.ExecuteAsync(new ActionContext(context.Origin, values, context.Query), cancellationToken);
        }
        finally
        {
            if (ownedImages is not null)
                foreach (var image in ownedImages) image.Dispose();
        }
    }

    private static bool IsValid(ActionInputDefinition input, object value) => input.Type switch
    {
        ActionInputType.Text => value is string,
        ActionInputType.Files => value is IReadOnlyList<string> files && (input.Multiple || files.Count <= 1),
        ActionInputType.Image => value is Mat,
        ActionInputType.ScreenCapture => value is ScreenCaptureResult,
        ActionInputType.Window => value is nint,
        ActionInputType.SearchItem => value is SearchViewItem,
        ActionInputType.Value => true,
        _ => false
    };

    private static bool IsPresent(ActionInputDefinition input, object? value) => value switch
    {
        null => false,
        string text => !string.IsNullOrWhiteSpace(text),
        IReadOnlyList<string> files when input.Type == ActionInputType.Files => files.Count > 0,
        ScreenCaptureResult capture => capture.Source is not null,
        Mat image => !image.IsDisposed && !image.Empty(),
        nint handle when input.Type == ActionInputType.Window => handle != 0,
        _ => true
    };

    // Child tasks can inherit the execution context and outlive the action. Do not retain the plugin there.
    private sealed class ActionScope : IDisposable
    {
        private readonly ActionScope? _previous = CurrentAction.Value;
        internal volatile bool Active = true;
        internal ActionScope() => CurrentAction.Value = this;
        public void Dispose()
        {
            Active = false;
            CurrentAction.Value = _previous;
        }
    }

    private sealed class Registration(ActionRegistry registry, ActionDefinition initial, IAction action, PluginCalls? calls)
        : IAction, IDisposable
    {
        private readonly string _id = initial.Id;
        private ActionRegistry? _registry = registry;
        internal IAction Action { get; } = action;
        internal PluginCalls? Calls { get; } = calls;

        // UI bindings retain actions after lookup. Expose the last metadata snapshot, not a
        // live plugin getter. Host actions (especially scenarios) keep their original identity.
        internal IAction Published => Calls is null ? Action : this;
        public ActionDefinition Definition { get; private set; } = initial;

        internal ActionDefinition? ReadDefinition()
        {
            if (Calls is null) return Action.Definition;
            using var call = Calls.TryEnter();
            if (call is null || _registry is null) return null;
            using var scope = new ActionScope();
            var definition = SnapshotPluginDefinition(Action.Definition);
            if (definition.Id != _id || Calls.IsStopping || _registry is null) return null;
            Definition = definition;
            return definition;
        }

        public ActionAvailability GetAvailability(ActionContext context)
        {
            using var call = Calls!.TryEnter();
            if (call is null || _registry is null) return ActionAvailability.Unavailable();
            using var scope = new ActionScope();
            return Action.GetAvailability(context);
        }

        public async ValueTask ExecuteAsync(ActionContext context, CancellationToken cancellationToken = default)
        {
            using var call = Calls!.Enter();
            ObjectDisposedException.ThrowIf(_registry is null, this);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, Calls.Stopping);
            using var scope = new ActionScope();
            await Action.ExecuteAsync(context, linked.Token);
        }

        IEnumerable<ActionSuggestion> IAction.GetSuggestions(ActionContext context) => GetSuggestions(context, default);

        internal IEnumerable<ActionSuggestion> GetSuggestions(ActionContext context, CancellationToken cancellationToken)
        {
            if (Calls is null)
            {
                foreach (var suggestion in Action.GetSuggestions(context)) yield return suggestion;
                yield break;
            }

            // Include enumerator disposal in the lease, but not the consumer's UI work.
            var suggestions = new List<ActionSuggestion>();
            using (var call = Calls.TryEnter())
            {
                if (call is null || _registry is null) yield break;
                using var scope = new ActionScope();
                foreach (var suggestion in Action.GetSuggestions(context))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (Calls.IsStopping || _registry is null) break;
                    suggestions.Add(suggestion.GetIconAction is { } icon
                        ? suggestion with { GetIconAction = GuardIcon(icon) } : suggestion);
                }
            }
            foreach (var suggestion in suggestions)
            {
                if (Calls.IsStopping || _registry is null) yield break;
                yield return suggestion;
            }
        }

        private readonly ConditionalWeakTable<WeakReference<Registration>, Func<SearchViewItem, Bitmap?>>? _icons =
            calls is null ? null : new();

        // A row keeps its icon alive only while both the row and its registration are live.
        private Func<SearchViewItem, Bitmap?> GuardIcon(Func<SearchViewItem, Bitmap?> icon)
        {
            var owner = new WeakReference<Registration>(this);
            _icons!.Add(owner, icon);
            return item =>
            {
                if (!owner.TryGetTarget(out var entry) || entry._registry is null ||
                    !entry._icons!.TryGetValue(owner, out var callback)) return null;
                using var call = entry.Calls!.TryEnter();
                if (call is null) return null;
                using var scope = new ActionScope();
                return callback(item);
            };
        }

        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _registry, null);
            _icons?.Clear();
            if (owner?._actions.TryRemove(new KeyValuePair<string, Registration>(_id, this)) == true)
                owner.NotifyChanged();
        }
    }
}
