using System.Diagnostics;
using Kitopia.Desktop.Abstractions;
using PluginCore;
using PluginCore.CustomScenario.Attribute.Scenario;
using Kitopia.Desktop.Abstractions.TextSelection;
using Kitopia.Desktop.Features.Indexing;

namespace Kitopia.Desktop.Features.CustomScenario;

[ScenarioMethodCategory("lang.kitopia.nodes.host.category")]
public sealed class HostScenarioNodes(IIndexService index, ITextSelectionService? selection = null,
    WindowProcessId? windowProcessId = null)
{
    private const int CandidateLimit = 100;
    private const string Query = "query=lang.kitopia.nodes.host.query";
    private const string Limit = "limit=lang.kitopia.nodes.host.limit";
    private const string Keys = "Keys=lang.kitopia.nodes.host.keys";
    private const string Names = "Names=lang.kitopia.nodes.host.names";

    private enum Scope { Files, Apps, All }

    [AutoUnbox]
    public sealed record SearchResults([property: AutoUnboxProperty] IReadOnlyList<string> Keys,
        [property: AutoUnboxProperty] IReadOnlyList<string> Names);

    [ScenarioMethodAttribute("lang.kitopia.nodes.host.search_files", Query, Limit,
        "Keys=lang.kitopia.scenario_input_file_paths", Names, Id = "host.search-files")]
    public ValueTask<SearchResults> SearchFilesAsync([SelfInput] string query, [SelfInput] int limit = 20,
        CancellationToken ct = default) => SearchAsync(query, limit, Scope.Files, ct);

    [ScenarioMethodAttribute("lang.kitopia.nodes.host.search_apps", Query, Limit, Keys, Names, Id = "host.search-apps")]
    public ValueTask<SearchResults> SearchAppsAsync([SelfInput] string query, [SelfInput] int limit = 20,
        CancellationToken ct = default) => SearchAsync(query, limit, Scope.Apps, ct);

    [ScenarioMethodAttribute("lang.kitopia.nodes.host.search_results", Query, Limit, Keys, Names, Id = "host.search-results")]
    public ValueTask<SearchResults> GetSearchResultsAsync([SelfInput] string query, [SelfInput] int limit = 20,
        CancellationToken ct = default) => SearchAsync(query, limit, Scope.All, ct);

    private async ValueTask<SearchResults> SearchAsync(string query, int limit, Scope scope, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(query) || limit <= 0) return new SearchResults([], []);

        // Filter the host's ranked page before applying the requested output limit.
        query = query.Trim();
        var results = scope == Scope.All
            ? await index.SearchAsync(query, CandidateLimit, ct).ConfigureAwait(false)
            : index.SearchPinyin(query, CandidateLimit, ct);
        ct.ThrowIfCancellationRequested();
        List<string> keys = [], names = [];
        foreach (var result in results)
        {
            ct.ThrowIfCancellationRequested();
            var entry = result.Source;
            if (string.IsNullOrWhiteSpace(entry.OnlyKey)) continue;
            var include = entry.FileType switch
            {
                FileType.应用程序 or FileType.UWP应用 => scope != Scope.Files,
                FileType.文件夹 => scope == Scope.All && Path.IsPathFullyQualified(entry.OnlyKey),
                FileType.文件 or FileType.图像 or FileType.Word文档 or FileType.Excel文档 or FileType.PPT文档 or
                    FileType.PDF文档 => scope != Scope.Apps && !entry.IsFolder && Path.IsPathFullyQualified(entry.OnlyKey),
                _ => false
            };
            if (!include) continue;
            keys.Add(entry.OnlyKey);
            names.Add(entry.DisplayName);
            if (keys.Count == Math.Min(limit, CandidateLimit)) break;
        }
        return new SearchResults(keys, names);
    }

    [AutoUnbox]
    public sealed record WindowProcess([property: AutoUnboxProperty] int Pid,
        [property: AutoUnboxProperty] string Name, [property: AutoUnboxProperty] string Executable);

    [ScenarioMethodAttribute("lang.kitopia.nodes.host.window_process", "handle=lang.kitopia.nodes.host.handle",
        "Pid=lang.kitopia.flow.pid", "Name=lang.kitopia.flow.processName", "Executable=lang.kitopia.flow.executable",
        Id = "host.window-process")]
    public WindowProcess GetWindowProcess(nint handle, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var pid = handle == 0 ? 0 : windowProcessId?.Invoke(handle) ?? 0;
        if (pid == 0) return new(0, "", "");
        string name = "";
        try
        {
            using var process = Process.GetProcessById(pid);
            name = process.ProcessName;
            return new(pid, name, process.MainModule?.FileName ?? "");
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or ArgumentException or
            InvalidOperationException or UnauthorizedAccessException or NotSupportedException or IOException)
        {
            return new(pid, name, "");
        }
    }

    [ScenarioMethodAttribute("lang.kitopia.nodes.host.selected_text", "return=lang.kitopia.nodes.text",
        Id = "host.selected-text")]
    public async ValueTask<string> GetSelectedTextAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (selection is null) return string.Empty;
        var snapshot = await selection.TryGetSelectionAsync(allowClipboardFallback: false, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return snapshot?.Text ?? string.Empty;
    }
}
