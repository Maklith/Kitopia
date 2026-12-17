using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Kitopia.Desktop.Features.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using OpenCvSharp;
using PluginCore;
using Scenario = Kitopia.Desktop.Features.CustomScenario.CustomScenario;

namespace Kitopia.Desktop.Features.Services.Plugin;

public sealed class ActionRegistry(IServiceProvider services) : IActionRegistry
{
    private readonly ConcurrentDictionary<string, IAction> _actions = new(StringComparer.Ordinal);

    public event EventHandler? ActionsChanged;

    public IReadOnlyList<IAction> GetActions(ActionSurface surface = ActionSurface.None) => _actions.Values
        .Where(action => surface == ActionSurface.None || (action.Definition.Surfaces & surface) != 0)
        .OrderBy(action => action.Definition.Order)
        .ThenBy(action => action.Definition.Name, StringComparer.Ordinal)
        .ToArray();

    public IAction? Find(string actionId) => _actions.GetValueOrDefault(actionId);

    public IDisposable Register(IAction action)
    {
        ArgumentNullException.ThrowIfNull(action);
        var definition = action.Definition ?? throw new ArgumentException("Action definition is required.", nameof(action));
        ArgumentException.ThrowIfNullOrWhiteSpace(definition.Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(definition.Name);
        if (!_actions.TryAdd(definition.Id, action))
            throw new InvalidOperationException($"An action with ID '{definition.Id}' is already registered.");
        ActionsChanged?.Invoke(this, EventArgs.Empty);
        return new Registration(this, definition.Id, action);
    }

    public bool Unregister(string actionId)
    {
        if (!_actions.TryRemove(actionId, out _)) return false;
        ActionsChanged?.Invoke(this, EventArgs.Empty);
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
        if (!_actions.TryGetValue(actionId, out var action))
            throw new KeyNotFoundException($"Action '{actionId}' is not registered.");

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
            if (!_actions.TryGetValue(actionId, out var current) || !ReferenceEquals(current, action))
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

    private sealed class Registration(ActionRegistry registry, string id, IAction action) : IDisposable
    {
        private ActionRegistry? _registry = registry;

        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _registry, null);
            if (owner?._actions.TryRemove(new KeyValuePair<string, IAction>(id, action)) == true)
                owner.ActionsChanged?.Invoke(owner, EventArgs.Empty);
        }
    }
}
