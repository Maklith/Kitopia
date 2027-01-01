using System.ComponentModel;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia.Threading;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Features.CustomScenario.Services;
using Kitopia.Desktop.Features.Services;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Feature.Localization;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using PluginCore;
using Scenario = Kitopia.Desktop.Features.CustomScenario.CustomScenario;

namespace Kitopia.Desktop.Features.Mcp;

public sealed class ScenarioTools(IServiceProvider services) : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
    private readonly Dictionary<string, ScenarioDraft> _drafts = new(StringComparer.Ordinal);
    private sealed record EditPlan(ScenarioOperation[] Operations, string? DraftId, int? Revision, string? ScenarioId,
        string? OriginalVersion, string CatalogVersion, long Created)
    {
        public long LastActivity { get; set; } = Created;

        public bool Expired(TimeProvider clock, long now) =>
            clock.GetElapsedTime(LastActivity, now) >= TimeSpan.FromMinutes(5) ||
            clock.GetElapsedTime(Created, now) >= TimeSpan.FromHours(1);
    }
    private readonly TimeProvider _clock = services.GetService<TimeProvider>() ?? TimeProvider.System;
    private readonly Dictionary<string, EditPlan> _plans = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SaveApproval> _approvals = new(StringComparer.Ordinal);

    private sealed class SaveApproval(string operation, bool triggers, TimeProvider clock) : IDisposable
    {
        private readonly KitopiaConfig _config = ConfigManger.Config;
        private readonly string _token = McpAccess.Token;
        private readonly McpPermission _permission = McpAccess.PermissionFor(ConfigManger.Config, operation);
        private readonly McpPermission _triggerPermission = McpAccess.PermissionFor(ConfigManger.Config, "triggers");
        private readonly CancellationTokenSource _expiry = new(TimeSpan.FromMinutes(5), clock);
        internal readonly string Id = Guid.NewGuid().ToString("N");
        internal Task<bool> Decision { get; private set; } = null!;
        internal bool Current => !_expiry.IsCancellationRequested && McpAccess.Enabled && _token == McpAccess.Token &&
            ReferenceEquals(_config, ConfigManger.Config) && McpAccess.PermissionFor(_config, operation) == _permission &&
            (!triggers || McpAccess.PermissionFor(_config, "triggers") == _triggerPermission);

        internal void Start(string detail) => Decision = Confirm(detail, _expiry.Token);

        private async Task<bool> Confirm(string detail, CancellationToken ct)
        {
            foreach (var gate in triggers ? new[] { operation, "triggers" } : [operation])
            {
                if (!Current) return false;
                var allowed = await McpAccess.ConfirmAsync(gate, detail, ct);
                LogManager.Logger.Information("MCP {Operation}: allowed={Allowed}", gate, allowed);
                if (!allowed) return false;
            }
            return true;
        }

        public void Dispose()
        {
            _expiry.Cancel();
            _expiry.Dispose();
        }
    }
    private readonly Dictionary<string, ScenarioRun> _runs = new(StringComparer.Ordinal);
    private bool _disposed;
    private ITaskEditorOpenService Editor => services.GetRequiredService<ITaskEditorOpenService>();
    private IActionRegistry? Registry => services.GetService<IActionRegistry>();

    // The desktop owns the live catalog, registered scenarios, editor and drafts on the UI thread.
    // Recheck the target after any prompt: the user or another client can edit it while the dialog is open.
    private Task<CallToolResult> OnUi(CancellationToken ct, Func<Task<object>> action) =>
        Dispatcher.UIThread.InvokeAsync(async () =>
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ct.ThrowIfCancellationRequested();
            try
            {
                var value = await action();
                if (value is CallToolResult result) return result;
                return Response(value);
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or McpException))
            {
                LogManager.Logger.Warning("MCP scenario operation failed: {Type}", ex.GetType().Name);
                throw new McpException("SCENARIO_OPERATION_FAILED: check parameters and refresh the graph");
            }
        });

    private static CallToolResult Response(object value, bool error = false)
    {
        var payload = JsonSerializer.SerializeToElement(value, Json);
        return new CallToolResult
        {
            IsError = error,
            StructuredContent = payload.ValueKind == JsonValueKind.Object ? payload : JsonSerializer.SerializeToElement(new { items = payload }, Json),
            Content = [new TextContentBlock { Text = payload.GetRawText() }]
        };
    }

    private async Task Authorize(string operation, string detail, CancellationToken ct)
    {
        var allowed = await McpAccess.ConfirmAsync(operation, detail, ct);
        ct.ThrowIfCancellationRequested();
        LogManager.Logger.Information("MCP {Operation}: allowed={Allowed}", operation, allowed);
        if (_disposed || !allowed) throw new McpException("ACCESS_DENIED");
    }

    private static Scenario Saved(string id) => CustomScenarioManger.CustomScenarios.FirstOrDefault(s => s.Uuid == id) switch
    {
        null => throw new McpException("SCENARIO_NOT_FOUND"),
        { IsOffline: true } => throw new McpException("OFFLINE_DRAFT: repair and reload in the desktop editor"),
        var scenario => scenario
    };

    private ScenarioDraft Draft(string id, int? expected = null)
    {
        if (!_drafts.TryGetValue(id, out var draft)) throw new McpException("DRAFT_NOT_FOUND");
        if (expected != null && draft.Revision != expected) throw new McpException("REVISION_CONFLICT: reload with scenario_get");
        return draft;
    }

    private void EnsureCurrent(Scenario saved, string version)
    {
        if (!ReferenceEquals(saved, Saved(saved.Uuid)) || saved.IsRunning || saved.IsRemoteDebugging || Editor.IsEditing(saved) ||
            version != ScenarioDraft.Version(saved) || !CustomScenarioManger.HasCurrentDefinition(saved))
            throw new McpException("REVISION_CONFLICT: close the editor, stop the run and reload the scenario");
    }

    private static string Summary(Scenario scenario) =>
        $"{scenario.Name} ({scenario.Uuid})\n{string.Join(" → ", scenario.Nodes.Take(64).Select(n => Lang.Get(n.Title ?? "")))}\n" +
        string.Join(", ", scenario.AutoTriggers);

    [McpServerTool(Name = "scenario_list", ReadOnly = true), Description("List saved scenarios with approval. Skip for new drafts.")]
    public Task<CallToolResult> List(CancellationToken ct, int offset = 0, int limit = 15) => OnUi(ct, async () =>
    {
        await Authorize("list", "", ct);
        return CustomScenarioManger.CustomScenarios.Skip(Math.Max(0, offset)).Take(Math.Clamp(limit, 1, 30))
            .Select(s => new { id = s.Uuid, s.Name });
    });

    [McpServerTool(Name = "scenario_get", ReadOnly = true), Description("Graph by id. Next offset: graph.nextOffset for drafts, nextOffset for saved scenarios. Constants and runtime data redacted.")]
    public Task<CallToolResult> Get(string id, CancellationToken ct, int offset = 0, int limit = 15,
        bool compact = false, bool layout = false) => OnUi(ct, async () =>
    {
        if (_drafts.TryGetValue(id, out var draft))
            return new { draftId = id, draft.Revision, graph = ScenarioDraft.Describe(draft.Graph, draft.Nodes, offset, limit, compact, layout) };
        await Authorize("read", id, ct);
        var scenario = Saved(id);
        return ScenarioDraft.Describe(scenario, ScenarioDraft.Index(scenario), offset, limit, compact, layout);
    });

    [McpServerTool(Name = "scenario_nodes", ReadOnly = true), Description("Start: mode=plan, 1-20 queries. For all Kitopia calls return only res.structuredContent ?? res.content, not both. Use refByTerm + nodes or example.edit. Explorer: set entry only; skip trigger lookup/config. compact=true skips guide; catalogVersion + knownIds for deltas. ids: ports; draftId+port: matches; check: fromType/toType; capabilities: rules. triggers=true lists built-ins plus cron:<five fields>, once:<local yyyy-MM-ddTHH:mm>, interval:<positive minutes>:<Unix start minute>, file:<absolute path>, directory:<absolute path>, process:<process name>. planId refreshes idle time.")]
    public Task<CallToolResult> Nodes(CancellationToken ct, string query = "", string[]? ids = null, string? draftId = null,
        string? port = null, int offset = 0, int limit = 10, bool triggers = false, string mode = "search",
        string[]? queries = null, string? inputType = null, string? outputType = null, string? category = null,
        bool? batch = null, string? fromType = null, string? toType = null, string? catalogVersion = null,
        string[]? knownIds = null, string? planId = null, bool? compact = null) => OnUi(ct, () =>
    {
        Task<object> Complete(object value)
        {
            var result = Response(value);
            if (planId != null)
            {
                var now = _clock.GetTimestamp();
                if (!_plans.TryGetValue(planId, out var plan) || plan.Expired(_clock, now))
                    throw new McpException("PLAN_NOT_FOUND: repeat dryRun");
                if (draftId != null && draftId != plan.DraftId)
                    throw new McpException("INVALID_PLAN: draftId does not match planId");
                plan.LastActivity = now;
            }
            return Task.FromResult<object>(result);
        }

        if (triggers)
        {
            var now = _clock.GetLocalNow();
            var examples = new[]
            {
                new { id = "cron:0 9 * * 1-5", name = "Local Cronos schedule (minute hour day month weekday)" },
                new { id = FormattableString.Invariant($"once:{now.AddDays(1):yyyy-MM-ddTHH:mm}"),
                    name = "Run once at local yyyy-MM-ddTHH:mm" },
                new { id = FormattableString.Invariant($"interval:15:{now.ToUnixTimeSeconds() / 60 + 15}"),
                    name = "Repeat every positive integer minutes from a Unix start minute" },
                new { id = "file:C:\\path\\to\\file.txt", name = "Run when the specified file changes" },
                new { id = "directory:C:\\path\\to\\directory", name = "Run when a file is created or changed below the directory" },
                new { id = "process:notepad", name = "Run when the process appears" }
            };
            return Complete(examples.Concat(CustomScenarioGlobe.Triggers.Select(p =>
                    new { id = p.Key, name = Lang.Get(p.Value.Name ?? p.Key) }))
                .Skip(Math.Max(0, offset)).Take(Math.Clamp(limit, 1, 30)));
        }
        var draft = draftId == null ? null : Draft(draftId);
        using var empty = draft == null ? new Scenario() : null;
        var catalog = new ScenarioCatalog(Registry, draft?.Graph ?? empty!);
        if (mode == "capabilities") return Complete(catalog.Capabilities(catalogVersion, compact == true));
        if (mode == "check") return Complete(catalog.Check(fromType, toType));
        if (mode is not ("search" or "plan")) throw new McpException("Unknown node query mode");
        if (ids != null) return Complete(catalog.Describe(ids));
        ConnectorItem? source = null;
        if (port != null)
        {
            var dot = port.LastIndexOf('.');
            if (dot <= 0 || draft == null || !draft.Nodes.TryGetValue(port[..dot], out var node) ||
                node is not ScenarioMethodNode method ||
                (source = method.Input.Concat(method.Output).FirstOrDefault(p => ScenarioCatalog.PortKey(p) == port[(dot + 1)..] ||
                    ScenarioGraphEditing.Binding(p) == port[(dot + 1)..])) == null)
                throw new McpException("UNKNOWN_PORT: read draft with scenario_get");
        }
        return Complete(catalog.Search(query, source, offset, limit, queries, inputType, outputType, category, batch,
            mode == "plan", catalogVersion, knownIds, compact));
    });

    [McpServerTool(Name = "scenario_edit", Destructive = false), Description("New: name, entry, steps + dryRun=true, then {planId,includeGraph:true} for draft + validation + compact graph (one use, 5 min idle, 1 h max). Supply each input without a usable default by value or reference. Only inputs marked ? may be omitted. Never guess paths or leave required inputs blank. Ask the user if unclear. Or operations: patch draftId + expectedRevision or fork scenarioId. Never saves or runs.")]
    public Task<CallToolResult> Edit(CancellationToken ct, ScenarioOperation[]? operations = null, string? draftId = null,
        int? expectedRevision = null, string? scenarioId = null, string? name = null, string? entry = null,
        ScenarioStep[]? steps = null, bool dryRun = false, string? description = null, string? planId = null,
        bool includeGraph = false) => OnUi(ct, async () =>
    {
        EditPlan? plan = null;
        if (planId != null)
        {
            if (dryRun || operations != null || steps != null || name != null || entry != null || description != null ||
                draftId != null || scenarioId != null || expectedRevision != null)
                throw new McpException("INVALID_PLAN: supply planId and optionally includeGraph");
            if (!_plans.TryGetValue(planId, out plan) || plan.Expired(_clock, _clock.GetTimestamp()))
                throw new McpException("PLAN_NOT_FOUND: repeat dryRun");
            operations = plan.Operations;
            draftId = plan.DraftId;
            scenarioId = plan.ScenarioId;
            expectedRevision = plan.Revision;
        }
        if (steps != null)
        {
            if (operations != null || draftId != null || scenarioId != null || steps.Length == 0)
                throw new McpException("Use steps only when creating a new draft without operations");
            operations = ScenarioStep.Expand(name, entry, steps, description);
        }
        else if (operations == null || name != null || entry != null || description != null)
            throw new McpException("Supply operations or steps with optional name and entry");
        if (draftId != null && (scenarioId != null || expectedRevision == null))
            throw new McpException("Specify only draftId and expectedRevision when editing a draft");
        await Authorize("draft", draftId ?? scenarioId ?? "", ct);
        if (scenarioId != null) await Authorize("edit", scenarioId, ct);
        // Another request can consume the same plan while a local permission prompt is open.
        if (plan != null && (!_plans.Remove(planId!) || plan.Expired(_clock, _clock.GetTimestamp())))
            throw new McpException("PLAN_NOT_FOUND: repeat dryRun");
        if (!dryRun && draftId == null && _drafts.Count >= 16) throw new McpException("DRAFT_LIMIT: discard an unused draft");
        var original = scenarioId == null ? null : Saved(scenarioId);
        if (original != null && (original.IsRunning || original.IsRemoteDebugging || Editor.IsEditing(original) || original.Nodes.Count < 2))
            throw new McpException("SCENARIO_BUSY_OR_INVALID");
        if (original != null && !CustomScenarioManger.HasCurrentDefinition(original))
            throw new McpException("REVISION_CONFLICT: reload the scenario from disk");
        var draft = draftId == null ? new ScenarioDraft(original) : Draft(draftId, expectedRevision);
        try
        {
            string? version = null;
            void CheckCatalog(string current)
            {
                if (plan != null && (plan.OriginalVersion != draft.OriginalVersion || current != plan.CatalogVersion))
                    throw new McpException("PLAN_STALE: target or catalog changed; repeat dryRun");
                version = current;
            }
            var key = dryRun ? Guid.NewGuid().ToString("N") : null;
            var diagnostics = draft.Apply(JsonSerializer.SerializeToElement(operations, Json), Registry, null, ct,
                dryRun, key, includeGraph, unpublished: draftId == null,
                checkCatalog: dryRun || plan != null ? CheckCatalog : null);
            if (dryRun)
            {
                var result = Response(diagnostics!);
                if (result.StructuredContent!.Value.TryGetProperty("planId", out _))
                {
                    var now = _clock.GetTimestamp();
                    if (_plans.Count >= 16)
                        _plans.Remove(_plans.MinBy(p => (Active: !p.Value.Expired(_clock, now), p.Value.LastActivity)).Key);
                    _plans.Add(key!, new(operations, draftId, expectedRevision, scenarioId, draft.OriginalVersion, version!, now));
                }
                if (draftId == null) draft.Graph.Dispose();
                return result;
            }
        }
        catch (Exception ex)
        {
            if (draftId == null) draft.Graph.Dispose();
            if (ex is ArgumentException && ex.Data["operationIndex"] is int index)
            {
                var op = operations[index];
                return Response(new { code = ex.Data["code"] ?? "INVALID_OPERATION", operationIndex = index,
                    op?.From, op?.To, op?.Port, actual = ex.Data["actual"], expected = ex.Data["expected"],
                    message = ex.TargetSite?.DeclaringType == typeof(ScenarioGraphEditing) ? ex.Message : null }, true);
            }
            throw;
        }
        _drafts[draft.Id] = draft;
        return Changed(draft, includeGraph);
    });

    private object Changed(ScenarioDraft draft, bool includeGraph = false)
    {
        if (_approvals.Remove(draft.Id, out var previous)) previous.Dispose();
        string? warning = null;
        try { Editor.Preview(draft.Id, () => ScenarioDraft.Copy(draft.Graph), false, draft.ArrangePreview); }
        catch (Exception ex)
        {
            // The batch has committed. Report its revision even when a window cannot be refreshed.
            LogManager.Logger.Warning("MCP preview refresh failed: {Type}", ex.GetType().Name);
            warning = "PREVIEW_REFRESH_FAILED: reopen preview with the returned revision";
        }
        if (includeGraph) return draft.Diagnostics(draft.Graph, draft.Nodes, includeGraph: true, warning: warning);
        return new { draftId = draft.Id, draft.Revision, warning, nodes = draft.Nodes.Count, edges = draft.Graph.Connections.Count,
            warnings = ScenarioDraft.ExecutionWarnings(draft.Graph, draft.Nodes).Take(10),
            start = ScenarioCatalog.Ports((ScenarioMethodNode)draft.Graph.Nodes[0], false),
            errors = ScenarioGraphEditing.Validate(draft.Graph).Take(10) };
    }

    [McpServerTool(Name = "scenario_validate", ReadOnly = true), Description("Static recheck; skip after edit with includeGraph.")]
    public Task<CallToolResult> Validate(string draftId, CancellationToken ct) => OnUi(ct, () =>
    {
        var draft = Draft(draftId);
        new ScenarioCatalog(Registry, draft.Graph).CheckAvailability();
        return Task.FromResult(draft.Diagnostics(draft.Graph, draft.Nodes));
    });

    [McpServerTool(Name = "scenario_manage"), Description("Draft id + expectedRevision: preview then save separately, discard or action=triggers to replace triggers. See scenario_nodes triggers=true for examples. Trigger formats: cron:<five fields>, once:<local yyyy-MM-ddTHH:mm>, interval:<positive minutes>:<Unix start minute>, file:<absolute path>, directory:<absolute path>, process:<process name>. Schedules and external triggers require no inputs; schedules run after save only. Missed minutes are skipped. First save: omit waitSeconds (default 40s). Only if pending, repeat save with same id, expectedRevision and returned approvalId. delete: saved id. Separate approvals.")]
    public Task<CallToolResult> Manage(string action, string id, CancellationToken ct, int? expectedRevision = null,
        string[]? triggers = null, string? approvalId = null, int waitSeconds = 40) => OnUi(ct, async () =>
    {
        if (approvalId != null && action != "save") throw new McpException("INVALID_APPROVAL");
        if (action == "delete")
        {
            var target = Saved(id);
            var version = ScenarioDraft.Version(target);
            await Authorize("delete", Summary(target), ct);
            EnsureCurrent(target, version);
            await CustomScenarioManger.RemoveAsync(target);
            return new { deleted = id };
        }
        if (expectedRevision == null) throw new McpException("expectedRevision required");
        var draft = Draft(id, expectedRevision);
        var graph = draft.Graph;
        switch (action)
        {
            case "preview":
                Editor.Preview(id, () => ScenarioDraft.Copy(graph), true, draft.ArrangePreview);
                return new { preview = id, draft.Revision };
            case "triggers":
                if (triggers == null) throw new McpException("Supply triggers, [] to clear");
                await Authorize("triggers", Summary(graph) + "\n→ " + string.Join(", ", triggers), ct);
                Draft(id, expectedRevision);
                draft.Apply(JsonSerializer.SerializeToElement(Array.Empty<object>()), Registry, triggers, ct);
                return Changed(draft);
            case "discard":
                if (_approvals.Remove(id, out var pending)) pending.Dispose();
                _drafts.Remove(id);
                Editor.ClosePreview(id);
                graph.Dispose();
                return new { discarded = id };
            case "save":
                if (waitSeconds is < 0 or > 40) throw new McpException("waitSeconds must be 0-40");
                var original = draft.Original;
                var errors = ScenarioGraphEditing.Validate(graph);
                if (errors.Count != 0) return new { saved = false, errors = errors.Take(30) };
                var compatibility = ScenarioDependencies.Check(graph);
                if (!compatibility.IsCompatible) return new { saved = false, dependencyIssues = compatibility.Issues };
                if (!McpAccess.Enabled) throw new McpException("ACCESS_DENIED");
                _approvals.TryGetValue(id, out var approval);
                if (approvalId != null && approval?.Id != approvalId) throw new McpException("APPROVAL_NOT_FOUND");
                if (approvalId == null)
                {
                    if (approval != null)
                    {
                        if (approval.Current && !approval.Decision.IsCompleted) throw new McpException("APPROVAL_PENDING: resume with approvalId");
                        _approvals.Remove(id);
                        approval.Dispose();
                    }
                    approval = new SaveApproval(original == null ? "save" : "overwrite",
                        graph.AutoTriggers.Count > 0 || original?.AutoTriggers.Count > 0, _clock);
                    _approvals.Add(id, approval);
                    approval.Start(Summary(graph));
                }
                // Only a live request can write. A detached dialog can finish but cannot commit the draft.
                var retain = false;
                try
                {
                    if (!approval!.Current) throw new McpException("ACCESS_DENIED");
                    if (!await approval.Decision.WaitAsync(TimeSpan.FromSeconds(waitSeconds), _clock, ct))
                        throw new McpException("ACCESS_DENIED");
                    ct.ThrowIfCancellationRequested();
                    if (!approval.Current || _approvals.GetValueOrDefault(id) != approval)
                        throw new McpException("ACCESS_DENIED");
                }
                catch (TimeoutException)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!approval!.Current || _approvals.GetValueOrDefault(id) != approval)
                        throw new McpException("ACCESS_DENIED");
                    retain = true;
                    return new { saved = false, pending = true, approvalId = approval.Id, id, expectedRevision,
                        next = "Repeat scenario_manage save with id, expectedRevision and approvalId; omit waitSeconds" };
                }
                finally
                {
                    if (!retain && _approvals.GetValueOrDefault(id) == approval)
                    {
                        _approvals.Remove(id);
                        approval!.Dispose();
                    }
                }
                Draft(id, expectedRevision);
                new ScenarioCatalog(Registry, graph).CheckAvailability();
                compatibility = ScenarioDependencies.Check(graph);
                if (!compatibility.IsCompatible) return new { saved = false, dependencyIssues = compatibility.Issues };
                if (original != null) EnsureCurrent(original, draft.OriginalVersion!);
                ct.ThrowIfCancellationRequested();
                var saved = original == null ? CustomScenarioManger.Save(graph) :
                    original.SaveEditedEntries(graph.ActionSurfaces, graph.InputValue,
                        graph.AutoCreatedInputNames, graph, includeSettings: true);
                if (!saved) throw new McpException("SAVE_FAILED: draft retained");
                _drafts.Remove(id);
                Editor.ClosePreview(id);
                if (original != null) graph.Dispose();
                return new { saved = true, scenarioId = graph.Uuid };
            default: throw new McpException("Unknown management action");
        }
    });

    public sealed record WatchText(int Group = -1, int Index = -1, bool Before = false, int Offset = 0, int Limit = 4096);

    [McpServerTool(Name = "scenario_run"), Description("start or debug: saved id, optional inputs. Real execution. debug: breakpoints = saved scenario_get node ids, empty/omitted pauses at first node. Then id = runId for status, stop, result or pause (next node). Poll status; when paused pass its stopId for watch (frame 0=current, showText=false), breakpoints (replace list, [] clears), step, inspectResult (execute then pause after success) or continue. Separate result approval for each watch and result. Watch lists 64 values per group from valueOffset. With showText=true, find textLength or beforeTextLength, then repeat watch with same frame, showText=true and text={group,index,before?,offset?,limit?} from that group and value. Returns original string page; follow nextOffset (UTF-16, limit 2-16384, default 4096).")]
    public Task<CallToolResult> Run(string action, string id, CancellationToken ct, JsonElement? inputs = null,
        string[]? breakpoints = null, string? stopId = null, int frame = 0, bool showText = false,
        WatchText? text = null, int valueOffset = 0) => OnUi(ct, async () =>
    {
        if (inputs != null && action is not ("start" or "debug") ||
            breakpoints != null && action is not ("debug" or "breakpoints") || action == "breakpoints" && breakpoints == null ||
            stopId != null && action is not ("watch" or "breakpoints" or "step" or "inspectResult" or "continue") ||
            frame < 0 || valueOffset < 0 || (frame != 0 || showText || valueOffset != 0) && action != "watch" ||
            text != null && (!showText || valueOffset != 0 || text.Group < 0 || text.Index < 0 ||
                text.Offset < 0 || text.Limit is < 2 or > 16384))
            throw new McpException("INVALID_RUN_ARGUMENTS");
        if (action is "start" or "debug")
        {
            var scenario = Saved(id);
            if (inputs != null && !scenario.Definition.Surfaces.HasFlag(ActionSurface.Scenario))
                throw new McpException("EXPLICIT_INPUTS_REQUIRE_SCENARIO_ENTRY");
            var version = ScenarioDraft.Version(scenario);
            await Authorize("run", $"{action}: {Summary(scenario)}\n{inputs}", ct);
            EnsureCurrent(scenario, version);
            if (_runs.Count >= 16)
            {
                var finished = _runs.FirstOrDefault(p => p.Value.Finished);
                if (finished.Value == null) throw new McpException("RUN_LIMIT");
                _runs.Remove(finished.Key);
                finished.Value.Dispose();
            }
            var run = new ScenarioRun(scenario, services, inputs, () => EnsureCurrent(scenario, version),
                action == "debug" ? breakpoints ?? [] : null);
            var runId = Guid.NewGuid().ToString("N");
            _runs.Add(runId, run);
            return run.State(runId);
        }
        if (!_runs.TryGetValue(id, out var current)) throw new McpException("RUN_NOT_FOUND");
        switch (action)
        {
            case "status": break;
            case "stop":
                await Authorize("run", "stop: " + current.Name, ct);
                if (!current.Finished) current.Stop();
                break;
            case "pause" or "breakpoints" or "step" or "inspectResult" or "continue" or "watch":
                current.CheckDebugState(action, stopId);
                var detail = action != "watch" ? action : text == null ? $"watch (frame={frame}, showText={showText}, valueOffset={valueOffset})" :
                    $"watch text (frame={frame}, group={text.Group}, index={text.Index}, before={text.Before}, offset={text.Offset}, limit={text.Limit})";
                await Authorize(action == "watch" ? "result" : "run", $"{detail}: {current.Name}", ct);
                return current.Debug(action, stopId, breakpoints, frame, showText, text, valueOffset);
            case "result":
                await Authorize("result", current.Name, ct);
                return current.Result();
            default: throw new McpException("Unknown run action");
        }
        return current.State();
    });

    public void Dispose()
    {
        _disposed = true;
        foreach (var approval in _approvals.Values) approval.Dispose();
        _approvals.Clear();
        foreach (var draft in _drafts.Values)
        {
            Editor.ClosePreview(draft.Id);
            draft.Graph.Dispose();
        }
        _drafts.Clear();
        _plans.Clear();
        foreach (var run in _runs.Values) run.Dispose();
        _runs.Clear();
    }
}
