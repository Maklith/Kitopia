using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Threading;
using Kitopia.Desktop.Features.Services;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Services.Downloads;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.Services.Plugin;
using Kitopia.Desktop.Features.Utils;
using Kitopia.Feature.Downloads;
using Kitopia.Feature.Localization;
using NuGet.Versioning;

namespace Kitopia.Desktop.Features.CustomScenario.Services;

public static class ScenarioMarketService
{
    private const int MaximumScenarioBytes = 2 * 1024 * 1024;
    private static readonly JsonSerializerOptions ApiOptions = new(JsonSerializerDefaults.Web);

    public static async Task<ScenarioMarketPage> GetScenariosAsync(int page, int pageSize, string keyword,
        bool own = false, CancellationToken cancellationToken = default, string? sourceUuid = null,
        IAccountService? account = null, HttpClient? httpClient = null)
    {
        using var request = CreateRequest(HttpMethod.Get,
            $"{(own ? "allself" : "all")}?page={page}&pageSize={pageSize}&query={Uri.EscapeDataString(keyword.Trim())}{(sourceUuid is null ? "" : $"&sourceUuid={Uri.EscapeDataString(sourceUuid)}")}", account ?? DesktopDownloads.Account);
        return await SendAsync<ScenarioMarketPage>(request, cancellationToken, httpClient);
    }

    public static async Task<ScenarioMarketItem> GetScenarioAsync(long id, CancellationToken cancellationToken = default,
        HttpClient? httpClient = null)
    {
        using var request = CreateRequest(HttpMethod.Get, id.ToString());
        return await SendAsync<ScenarioMarketItem>(request, cancellationToken, httpClient);
    }

    public static async Task<List<ScenarioRelease>> GetReleasesAsync(long id, CancellationToken cancellationToken = default,
        HttpClient? httpClient = null)
    {
        using var request = CreateRequest(HttpMethod.Get, $"{id}/releases");
        return await SendAsync<List<ScenarioRelease>>(request, cancellationToken, httpClient);
    }

    internal static ScenarioRelease? SelectRecommendedRelease(IEnumerable<ScenarioRelease> releases) =>
        releases.Where(release => release.CanDownload &&
            (release.IsPublished || release.IsPendingReview && release.IsArtifactPublished) &&
            NuGetVersion.TryParse(release.Version, out _) && release.DependencySummary?.Matches == true)
            .MaxBy(release => NuGetVersion.Parse(release.Version), VersionComparer.VersionRelease);

    public static async Task<ScenarioMarketItem> UploadAsync(CustomScenario scenario, bool isPublic,
        CancellationToken cancellationToken = default, string? version = null, string? detail = null,
        IEnumerable<string>? tags = null, long? scenarioId = null)
    {
        if (!scenario.VerifyGraph()) throw new InvalidOperationException(scenario.InitError);
        var json = ScenarioDependencies.Serialize(scenario);
        if (json.Length > MaximumScenarioBytes) throw new InvalidOperationException("情景 JSON 不能超过 2 MiB。");
        using var request = CreateRequest(HttpMethod.Post, "upload");
        using var body = new MultipartFormDataContent();
        using var file = new ByteArrayContent(json);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        body.Add(file, "file", $"{scenario.Uuid}.json");
        body.Add(new StringContent(isPublic.ToString()), "isPublic");
        if (version is not null) body.Add(new StringContent(version), "version");
        if (detail is not null) body.Add(new StringContent(detail), "detail");
        if (tags is not null) body.Add(new StringContent(JsonSerializer.Serialize(tags)), "tags");
        if (scenarioId is not null) body.Add(new StringContent(scenarioId.Value.ToString()), "scenarioId");
        request.Content = body;
        return await SendAsync<ScenarioMarketItem>(request, cancellationToken);
    }

    public static async Task<ScenarioMarketItem> UpdateInformationAsync(long id, string name, string description,
        IEnumerable<string> tags, bool isPublic, CancellationToken cancellationToken = default)
    {
        using var request = CreateRequest(HttpMethod.Put, id.ToString());
        request.Content = JsonContent.Create(new { name, description, tags = tags.ToArray(), isPublic });
        return await SendAsync<ScenarioMarketItem>(request, cancellationToken);
    }

    public static async Task UpdateReleaseDetailAsync(long id, string version, string detail,
        CancellationToken cancellationToken = default)
    {
        using var request = CreateRequest(HttpMethod.Put,
            $"{id}/releases/{Uri.EscapeDataString(version)}/detail");
        request.Content = JsonContent.Create(new { detail });
        await SendFlagAsync(request, cancellationToken);
    }

    public static async Task WithdrawReleaseAsync(long id, string version, CancellationToken cancellationToken = default)
    {
        using var request = CreateRequest(HttpMethod.Delete, $"{id}/releases/{Uri.EscapeDataString(version)}");
        await SendFlagAsync(request, cancellationToken);
    }

    public static async Task CancelReviewAsync(long id, Guid reviewId, CancellationToken cancellationToken = default)
    {
        using var request = CreateRequest(HttpMethod.Delete, $"{id}/reviews/{reviewId}");
        await SendFlagAsync(request, cancellationToken);
    }

    public static async Task DeleteAsync(long id, CancellationToken cancellationToken = default)
    {
        using var request = CreateRequest(HttpMethod.Delete, id.ToString());
        await SendFlagAsync(request, cancellationToken);
    }

    private static HttpRequestMessage CreateRequest(HttpMethod method, string path) =>
        CreateRequest(method, path, DesktopDownloads.Account);

    private static HttpRequestMessage CreateRequest(HttpMethod method, string path, IAccountService? account)
    {
        var request = new HttpRequestMessage(method, $"{ConfigManger.ApiUrl.TrimEnd('/')}/api/v1/scenario/{path}");
        var token = account?.CurrentToken;
        if (!string.IsNullOrWhiteSpace(token))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    internal static async Task<T> SendAsync<T>(HttpRequestMessage request, CancellationToken cancellationToken,
        HttpClient? httpClient = null)
    {
        using var response = await (httpClient ?? PluginNetworkService.HttpClient).SendAsync(request, cancellationToken);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new HttpRequestException(response.StatusCode == HttpStatusCode.Unauthorized
                ? "登录凭据已失效，请重新登录。"
                : "当前登录未获得情景管理权限，请重新授权。", null, response.StatusCode);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        var root = document.RootElement;
        if (!response.IsSuccessStatusCode || !root.TryGetProperty("flag", out var flag) || flag.ValueKind != JsonValueKind.True)
        {
            var message = root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.String
                ? data.GetString() : "请求失败，请刷新后重试。";
            throw new InvalidOperationException(message);
        }
        return root.GetProperty("data").Deserialize<T>(ApiOptions)
            ?? throw new JsonException("情景市场返回了空数据。");
    }

    private static async Task SendFlagAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var response = await PluginNetworkService.HttpClient.SendAsync(request, cancellationToken);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new HttpRequestException(response.StatusCode == HttpStatusCode.Unauthorized
                ? "登录凭据已失效，请重新登录。"
                : "当前登录未获得情景管理权限，请重新授权。", null, response.StatusCode);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        var root = document.RootElement;
        if (!response.IsSuccessStatusCode || !root.TryGetProperty("flag", out var flag) || flag.ValueKind != JsonValueKind.True)
        {
            var message = root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.String
                ? data.GetString() : "请求失败，请刷新后重试。";
            throw new InvalidOperationException(message);
        }
    }

    internal static async Task ApplyMarketTagsAsync(JsonObject root, long id, HttpClient? httpClient,
        CancellationToken cancellationToken)
    {
        if (root["Tags"] is not null) return;

        try
        {
            var metadata = await GetScenarioAsync(id, cancellationToken, httpClient);
            root["Tags"] = JsonSerializer.SerializeToNode(metadata.Tags, ApiOptions);
        }
        catch (Exception exception) when (exception is HttpRequestException or InvalidOperationException or JsonException ||
                                           exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            LogManager.Logger.Warning(exception, "无法读取情景 {ScenarioId} 的标签，继续导入情景", id);
            root["Tags"] = new JsonArray();
        }
    }

    internal static string PrepareImport(JsonObject root)
    {
        if (root["Name"] is not JsonValue name || !name.TryGetValue<string>(out var text) || string.IsNullOrWhiteSpace(text) ||
            root["Nodes"] is null || root["Connections"] is null)
            throw new JsonException("情景 JSON 缺少名称、节点或连接。");
        var uuid = Guid.NewGuid().ToString();
        root["Uuid"] = uuid;
        if (root["AutoTriggers"] is JsonObject triggers)
            triggers["$values"] = new JsonArray();
        else root["AutoTriggers"] = new JsonArray();
        root["RunHotKey"] = null;
        root["StopHotKey"] = null;
        root["ExecutionManual"] = true;
        root["IsRunning"] = false;
        root["IsActive"] = false;
        root["LastRun"] = DateTime.MinValue;
        return uuid;
    }

    internal static async Task<JsonObject> DownloadScenarioAsync(long id, string? version, HttpClient client,
        DownloadManager manager, CancellationToken cancellationToken)
    {
        using var request = CreateRequest(HttpMethod.Get,
            $"{id}/manifest{(version is null ? "" : $"?version={Uri.EscapeDataString(version)}")}", manager.Account);
        var download = KitopiaPaths.GetTempFilePath($"scenario-{Guid.NewGuid():N}");
        var path = Path.Combine(download, "scenario.json");
        try
        {
            var manifest = await manager.GetManifestAsync(client, request, "scenario", cancellationToken)
                ?? throw new InvalidDataException("情景清单请求没有返回签名清单。");
            if (manifest.ScenarioId != id || version is not null && manifest.Version != version)
                throw new InvalidDataException("情景签名清单与下载请求不一致。");
            if (manifest.FileSize > MaximumScenarioBytes) throw new InvalidDataException("情景 JSON 超过 2 MiB。");

            await manager.DownloadAsync(client, manifest, path, null, cancellationToken);
            await using var verifiedFile = await manager.OpenVerifiedAsync(path, manifest, cancellationToken);
            if (verifiedFile.Length > MaximumScenarioBytes)
                throw new InvalidDataException("情景 JSON 超过 2 MiB。");
            var root = await JsonNode.ParseAsync(verifiedFile,
                documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false },
                cancellationToken: cancellationToken) as JsonObject ?? throw new JsonException("情景 JSON 无效。");
            if (root["Uuid"] is not JsonValue value || !value.TryGetValue<string>(out var sourceUuid) ||
                !Guid.TryParse(manifest.SourceUuid, out var expectedUuid) ||
                !Guid.TryParse(sourceUuid, out var actualUuid) || actualUuid != expectedUuid)
                throw new InvalidDataException("情景内容标识与签名清单不一致。");
            return root;
        }
        catch (HttpRequestException exception) when (exception.StatusCode is HttpStatusCode.Unauthorized or
                                                       HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
        {
            throw new InvalidOperationException("情景不存在或无权访问，请检查公开状态和登录授权。", exception);
        }
        finally
        {
            DownloadManager.TryDeleteTemporary(download, directory: true);
        }
    }

    public static async Task<ScenarioCompatibility> CheckCompatibilityAsync(long id, string version,
        CancellationToken cancellationToken = default)
    {
        var root = await DownloadScenarioAsync(id, version, PluginNetworkService.HttpClient,
            DesktopDownloads.Manager, cancellationToken);
        PrepareImport(root);
        return await Dispatcher.UIThread.InvokeAsync(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var graph = CustomScenarioManger.ReadGraph(root);
                return CheckGraph(graph);
            }
            catch (ScenarioCompatibilityException error) { return error.Compatibility; }
        });
    }

    private static ScenarioCompatibility CheckGraph(CustomScenario graph)
    {
        var compatibility = ScenarioDependencies.Check(graph);
        if (!compatibility.IsCompatible || graph.VerifyGraph()) return compatibility;
        return new(compatibility.Dependencies, [new("INVALID_GRAPH", graph.Name, graph.InitError!)]);
    }

    public static async Task<CustomScenario> ImportAsync(long id, CancellationToken cancellationToken = default,
        string? version = null, DownloadManager? manager = null, HttpClient? httpClient = null)
    {
        if (version is null)
        {
            var releases = await GetReleasesAsync(id, cancellationToken, httpClient);
            version = SelectRecommendedRelease(releases)?.Version
                ?? throw new InvalidOperationException(Lang.Get("lang.kitopia.scenarios.no_recommended_version"));
        }
        var root = await DownloadScenarioAsync(id, version, httpClient ?? PluginNetworkService.HttpClient,
            manager ?? DesktopDownloads.Manager, cancellationToken);
        await ApplyMarketTagsAsync(root, id, httpClient, cancellationToken);

        var uuid = PrepareImport(root);
        return await Dispatcher.UIThread.InvokeAsync(() => ImportVerified(root, uuid, cancellationToken));
    }

    internal static CustomScenario ImportVerified(JsonObject root, string uuid, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var graph = CustomScenarioManger.ReadGraph(root);
        var path = KitopiaPaths.GetCustomScenarioFilePath(uuid);
        var created = false;
        try
        {
            var compatibility = CheckGraph(graph);
            if (!compatibility.IsCompatible) throw new ScenarioCompatibilityException(compatibility);
            cancellationToken.ThrowIfCancellationRequested();
            var json = ScenarioDependencies.Serialize(graph);
            Directory.CreateDirectory(KitopiaPaths.CustomScenariosDirectory);
            using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                file.Write(json);
            }
            cancellationToken.ThrowIfCancellationRequested();
            CustomScenarioManger.RegisterImported(graph, json);
            return graph;
        }
        catch
        {
            graph.Dispose();
            if (created) File.Delete(path);
            throw;
        }
    }
}

public sealed class ScenarioMarketPage
{
    public List<ScenarioMarketItem> Items { get; init; } = [];
    public int TotalCount { get; init; }
    public int TotalPages { get; init; }
}

// Market metadata is advisory. Only a verified graph can produce an actionable repair.
public sealed class ScenarioDependencySummary
{
    public string Source { get; init; } = "unknown";
    public Dictionary<string, string>? Dependencies { get; init; }
    public Dictionary<string, string[]>? ScenarioNodes { get; init; }
    public bool RequiresMedia { get; init; }
    public int? FormatVersion { get; init; }
    public string? RuntimeVersion { get; init; }

    private bool HasNodeCatalog => ScenarioNodes is not null && ScenarioNodes.All(pair =>
        (pair.Key == "Kitopia" || Dependencies?.ContainsKey(pair.Key) == true) &&
        pair.Value is { Length: > 0 } && !pair.Value.Any(string.IsNullOrWhiteSpace));
    private bool Declared => Source == "declared" && Dependencies is not null && HasNodeCatalog &&
        (FormatVersion is null or 1
            ? RuntimeVersion is null && Dependencies.ContainsKey("Kitopia") &&
              (!RequiresMedia || Dependencies.ContainsKey("kitopiaffmpeg") && Dependencies.ContainsKey("kitopiaex"))
            : (FormatVersion == ScenarioDependencies.CurrentFormat && RuntimeVersion is null ||
               FormatVersion == 2 && !string.IsNullOrWhiteSpace(RuntimeVersion)) &&
              (!RequiresMedia || Dependencies.ContainsKey("kitopiaffmpeg")));

    private IEnumerable<string> Problems(Dictionary<string, string[]>? nodes)
    {
        var versions = ScenarioDependencies.CheckVersions(Dependencies ?? [],
            RequiresMedia && FormatVersion is null or 1 ? ScenarioDependencies.LegacyMediaRequirement : null,
            FormatVersion, RuntimeVersion);
        foreach (var issue in versions) yield return issue.Message;
        if (nodes is null) yield break;
        foreach (var (provider, ids) in nodes)
        {
            if (versions.Any(issue => issue.Name == provider)) continue;
            var missing = ScenarioDependencies.MissingMethods(provider, ids);
            if (missing.Length == 0) continue;
            yield return Lang.Format(provider is "Kitopia" or PluginReleaseRules.HostBundledPluginNameSign
                ? "lang.kitopia.scenarios.bundled_method" : "lang.kitopia.scenarios.missing_nodes",
                provider, string.Join(", ", missing));
        }
    }

    internal bool Matches => Declared && !Problems(ScenarioNodes).Any();
    public string StatusText => Lang.Get(Source == "inferred" && HasNodeCatalog ? "lang.kitopia.scenarios.inferred" :
        !Declared ? "lang.kitopia.scenarios.unknown" : !Problems(ScenarioNodes).Any() ? "lang.kitopia.scenarios.satisfied" :
        "lang.kitopia.scenarios.unsatisfied");
    public string Details
    {
        get
        {
            if (Source == "unknown") return string.Empty;
            var lines = new List<string>();
            if (FormatVersion is not null) lines.Add(Lang.Format("lang.kitopia.scenarios.format_version", FormatVersion));
            if (FormatVersion == 2 && RuntimeVersion is not null)
                lines.Add(Lang.Format("lang.kitopia.scenarios.runtime_version", RuntimeVersion));
            if (Dependencies is not null)
                foreach (var (name, range) in Dependencies) lines.Add($"{name}  {range}");
            var nodes = HasNodeCatalog ? ScenarioNodes : null;
            if (nodes is null) lines.Add(Lang.Get("lang.kitopia.scenarios.node_catalog_unknown"));
            else
                foreach (var (provider, ids) in nodes) lines.Add($"{provider}: {string.Join(", ", ids)}");
            lines.AddRange(Problems(nodes));
            return string.Join(Environment.NewLine, lines);
        }
    }
}

public sealed class ScenarioMarketItem
{
    public ScenarioDependencySummary? DependencySummary { get; init; }
    public string DependencyStatus => DependencySummary?.StatusText ?? Lang.Get("lang.kitopia.scenarios.unknown");
    public long Id { get; init; }
    public string SourceUuid { get; init; } = "";
    public string Name { get; init; } = "";
    public string Description { get; init; } = "";
    public string? AuthorNickname { get; init; }
    public string? AuthorUserName { get; init; }
    public string[] Tags { get; init; } = [];
    public decimal AverageRating { get; init; }
    public int RatingCount { get; init; }
    public int PublicationStatus { get; init; }
    public DateTime CreateTime { get; init; }
    public DateTime Updatetime { get; init; }
    public string? LastVersion { get; init; }
    public string? LatestReleaseVersion { get; init; }
    public int? LatestReleaseStatus { get; init; }
    public ScenarioMarketReview? Review { get; init; }
    public long DownloadCounts { get; init; }
    public bool CanManage { get; init; }
    public string Author => !string.IsNullOrWhiteSpace(AuthorNickname) ? AuthorNickname :
        !string.IsNullOrWhiteSpace(AuthorUserName) ? AuthorUserName : "未知作者";
    public string DescriptionDisplay => string.IsNullOrWhiteSpace(Description) ? "暂无简介" : Description;
    public string AuthorInitial => string.IsNullOrWhiteSpace(Author) ? "?" : Author[..1].ToUpperInvariant();
    public bool HasRatings => RatingCount > 0;
    public string RatingScoreText => HasRatings ? AverageRating.ToString("F1") : "";
    public string RatingDisplayText => HasRatings ? Lang.Format("lang.kitopia.messages.value_value_ratings", AverageRating, RatingCount) : "暂无评分";
    public string VersionAndDateText => $"v{LastVersion ?? "—"} · {(Updatetime == default ? "—" : Updatetime.ToString("M月d日"))}";
    public string DownloadCountText => Lang.Format("lang.kitopia.messages.value_downloads", DownloadCounts);
    public string LatestReleaseStatusText => LatestReleaseStatus switch
    {
        0 => "草稿",
        1 => "已发布",
        2 => "已撤回",
        3 => "待审核",
        4 => "已驳回",
        _ => ""
    };
    public string LatestReleaseText => string.IsNullOrWhiteSpace(LatestReleaseVersion) || string.IsNullOrWhiteSpace(LatestReleaseStatusText)
        ? ""
        : $"提交：{LatestReleaseStatusText} · v{LatestReleaseVersion}";
    public bool HasPendingReview => Review?.Status == 0;
    public bool CanWithdraw => CanManage && !string.IsNullOrWhiteSpace(LastVersion) && LatestReleaseStatus is not 2 and not 3;
    public bool CanCancelReview => CanManage && Review?.Status == 0;
    public string ReviewActionText => Review?.Kind == 2 ? "取消版本审核" : "取消信息审核";
    public bool IsPublic => PublicationStatus == 2;
    public bool IsPendingPublication => PublicationStatus == 1;
    public bool IsPrivate => PublicationStatus == 0;
    public string Visibility => PublicationStatus switch { 1 => "待公开审核", 2 => "公开", _ => "私有" };
    public string ReviewText => Review is null ? "" :
        $"{Review.Status switch { 0 => "待审核", 1 => "审核通过", 2 => "审核拒绝", _ => "已撤回" }} {Review.ReviewComment}";
}

public sealed record ScenarioMarketReview(int Status, string? ReviewComment)
{
    public Guid Id { get; init; }
    public int Kind { get; init; }
    public string? Version { get; init; }
    public string? Detail { get; init; }
    public string? Name { get; init; }
    public string? Description { get; init; }
    public string[] Tags { get; init; } = [];
};

public sealed class ScenarioRelease
{
    public ScenarioDependencySummary? DependencySummary { get; init; }
    public string DependencyStatus => DependencySummary?.StatusText ?? Lang.Get("lang.kitopia.scenarios.unknown");
    public bool HasRequirements => DependencySummary is { Source: not "unknown" } and
        ({ FormatVersion: not null } or { RuntimeVersion: not null } or { Dependencies.Count: > 0 } or { ScenarioNodes.Count: > 0 });
    public bool IsRecommended { get; internal set; }
    public bool IsArtifactPublished { get; init; }
    public long Id { get; init; }
    public string Version { get; init; } = "";
    public string Detail { get; init; } = "";
    public int Status { get; init; }
    public Guid? SubmissionId { get; init; }
    public DateTime CreateTime { get; init; }
    public DateTime Updatetime { get; init; }
    public bool IsCurrent { get; init; }
    public bool CanDownload { get; init; }
    public bool CanEdit { get; init; }
    public bool CanWithdraw { get; init; }
    public bool CanCancelReview { get; init; }
    public string? CandidateDetail { get; init; }
    public string? ReviewComment { get; init; }
    public DateTime? ReviewedAt { get; init; }
    public List<ScenarioReleaseReview> Reviews { get; init; } = [];

    public string DisplayVersion => $"v{Version}";
    public string CreateTimeText => CreateTime == default ? "" : $"提交于 {CreateTime:yyyy年M月d日 HH:mm}";
    public string StatusText => Status switch
    {
        1 => "已发布",
        2 => "已撤回",
        3 => "待审核",
        4 => "已拒绝",
        _ => "草稿"
    };
    public bool IsPublished => Status == 1;
    public bool IsPendingReview => Status == 3;
    public bool IsWithdrawn => Status == 2;
    public bool IsRejected => Status == 4;
    public bool IsDraft => Status == 0;
    public bool HasCandidateDetail => CanCancelReview && CandidateDetail is not null;
    public bool HasReviewHistory => Reviews.Count > 0 || !string.IsNullOrWhiteSpace(ReviewComment) || ReviewedAt.HasValue;
    public string ReviewHistoryText => Reviews.Count == 0 ? "审核记录" : $"审核记录（{Reviews.Count}）";
}

public sealed class ScenarioReleaseReview
{
    public Guid Id { get; init; }
    public int Status { get; init; }
    public string? Detail { get; init; }
    public string? ReviewComment { get; init; }
    public DateTime CreateTime { get; init; }
    public DateTime? ReviewedAt { get; init; }
    public string StatusText => Status switch
    {
        0 => "待审核",
        1 => "已通过",
        2 => "已拒绝",
        _ => "已取消"
    };
    public bool IsPending => Status == 0;
    public bool IsApproved => Status == 1;
    public bool IsRejected => Status == 2;
    public string CreateTimeText => CreateTime == default ? "" : $"记录于 {CreateTime:yyyy年M月d日 HH:mm}";
};
