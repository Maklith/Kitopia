using Kitopia.Feature.Localization;
using Newtonsoft.Json;
using PluginCore;

namespace Kitopia.Desktop.Features.Services.Plugin;

public sealed class PluginApiResponse<T>
{
    public bool Flag { get; set; }
    public T? Data { get; set; }
}

public sealed class PluginPage
{
    public List<OnlinePluginInfo> Items { get; set; } = [];
    public int Page { get; set; }
    public int PageSize { get; set; }
    public int TotalCount { get; set; }
    public int TotalPages { get; set; }
}

public sealed class PluginTag
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
}

public sealed class PluginPlatformCompatibility
{
    public string Source { get; set; } = "unknown";
    public int ManifestVersion { get; set; }
    public string? SdkVersion { get; set; }
    public Dictionary<string, string> Dependencies { get; set; } = [];
    public Dictionary<string, string> OptionalDependencies { get; set; } = [];
    public string[]? ScenarioNodes { get; init; }

    [JsonIgnore]
    public bool? SupportsHost => Source is "declared" or "legacy"
        ? PluginDependencyService.SupportsHost(ManifestVersion, SdkVersion, Dependencies)
        : null;
}

public sealed class VersionDetail
{
    public int Id { get; set; }
    public long? AuditEntryId { get; set; }
    public Guid? SubmissionId { get; set; }
    public long PluginId { get; set; }
    public string Version { get; set; } = string.Empty;
    public string Detail { get; set; } = string.Empty;
    public List<string> AvailablePlatforms { get; set; } = [];
    public int Status { get; set; }
    public DateTime CreateTime { get; set; }
    public DateTime Updatetime { get; set; }
    public string? ReviewComment { get; set; }
    public DateTime? ReviewedAt { get; set; }
    public bool IsCurrent { get; set; }
    public bool CanDownload { get; set; }
    public bool CanDownloadOnCurrentPlatform =>
        CanDownload && PluginNetworkService.SupportsCurrentPlatform(AvailablePlatforms);
    [JsonProperty("compatibilityByPlatform")]
    public Dictionary<string, PluginPlatformCompatibility>? CompatibilityByPlatform { get; set; }

    internal PluginPlatformCompatibility? GetCompatibility(string runtimeIdentifier) =>
        PluginNetworkService.NormalizePlatformIdentifier(runtimeIdentifier) is { } rid
            ? CompatibilityByPlatform?.GetValueOrDefault(rid)
            : null;

    [JsonIgnore]
    public PluginPlatformCompatibility? CurrentPlatformCompatibility =>
        GetCompatibility(PluginNetworkService.GetCurrentRuntimeIdentifier());

    // Unknown metadata permits an explicit install; the signed package still has to pass host checks.
    [JsonIgnore]
    public bool CanInstallOnCurrentPlatform => CanDownloadOnCurrentPlatform && CurrentPlatformCompatibility?.SupportsHost != false;

    [JsonIgnore]
    public bool IsRecommended { get; internal set; }

    [JsonIgnore]
    public string CompatibilityText
    {
        get
        {
            if (!CanDownloadOnCurrentPlatform) return string.Empty;
            var summary = CurrentPlatformCompatibility;
            if (summary?.SupportsHost is not bool supported)
                return Lang.Get("lang.kitopia.plugins.compatibility_unknown");

            var requirement = summary.ManifestVersion >= 2
                ? $"Kitopia SDK {summary.SdkVersion ?? Lang.Get("lang.kitopia.unknown")}"
                : $"Kitopia {summary.Dependencies.GetValueOrDefault("Kitopia") ?? "*"}";
            return Lang.Format(supported ? "lang.kitopia.plugins.host_requirement"
                : "lang.kitopia.plugins.host_incompatible", requirement);
        }
    }

    public bool CanEdit { get; set; }
    public bool CanWithdraw { get; set; }
    public bool CanCancelReview { get; set; }
    public string? CurrentDetail { get; set; }
    public string? CandidateDetail { get; set; }
    public List<string> CandidatePlatforms { get; set; } = [];
    public List<VersionDetail> Events { get; set; } = [];

    public string FormattedVersion => !string.IsNullOrWhiteSpace(Version) ? $"v{Version}" : "—";

    public string FormattedCreateTime =>
        CreateTime != default ? $"提交于 {CreateTime:yyyy年M月d日 HH:mm}" : string.Empty;

    public string FormattedRecordTime =>
        CreateTime != default ? $"记录于 {CreateTime:yyyy年M月d日 HH:mm}" : string.Empty;

    public string FormattedReviewedTime =>
        ReviewedAt is { } time ? $"审核于 {time:yyyy年M月d日 HH:mm}" : string.Empty;

    public bool HasReviewComment => !string.IsNullOrWhiteSpace(ReviewComment);
    public bool HasReviewedAt => ReviewedAt.HasValue;
    public string CurrentDetailDisplay => string.IsNullOrWhiteSpace(CurrentDetail) ? Detail : CurrentDetail;
    public string CandidateDetailDisplay => string.IsNullOrWhiteSpace(CandidateDetail) ? "未填写说明" : CandidateDetail;

    public string StatusText =>
        Status switch
        {
            0 => "草稿",
            1 => "已发布",
            2 => "已撤回",
            3 => "待审核",
            4 => "已拒绝",
            _ => "未知"
        };

    public bool IsDraft => Status == 0;
    public bool IsPublished => Status == 1;
    public bool IsWithdrawn => Status == 2;
    public bool IsPendingReview => Status == 3;
    public bool IsRejected => Status == 4;

    public bool HasCandidateDetail => CanCancelReview && CandidateDetail is not null;
    public bool HasReviewHistory => Events.Count > 0 || !string.IsNullOrWhiteSpace(ReviewComment) || ReviewedAt.HasValue;
    public bool HasStandaloneReview => Events.Count == 0 && (!string.IsNullOrWhiteSpace(ReviewComment) || ReviewedAt.HasValue);
    public string ReviewHistoryText => Events.Count == 0 ? "审核记录" : $"审核记录（{Events.Count}）";

    public IReadOnlyList<string> DisplayPlatforms =>
        (CandidatePlatforms is { Count: > 0 } ? CandidatePlatforms : AvailablePlatforms) is { Count: > 0 } platforms
            ? platforms.Select(PluginInfoUiHelper.FormatPlatformName).Distinct().ToList()
            : [];
}

public sealed class UserBaseInfo
{
    public string? UserName { get; set; }
}

public sealed class OnlinePluginInfo
{
    public long Id { get; set; }
    public int AuthorId { get; set; }
    public string? AuthorUserName { get; set; }
    public string? AuthorNickname { get; set; }
    public string Name { get; set; } = string.Empty;
    public string NameSign { get; set; } = string.Empty;
    public bool IsPublic { get; set; }
    public int PublicationStatus { get; set; }
    public string? LastVersion { get; set; }
    public string? DescriptionShort { get; set; }
    public string? Description { get; set; }
    public List<string> SupportSystems { get; set; } = [];
    public List<string> AvailablePlatforms { get; set; } = [];
    public List<PluginTag> Tags { get; set; } = [];
    public long DownloadCounts { get; set; }
    public double AverageRating { get; set; }
    public int RatingCount { get; set; }
    public DateTime CreateTime { get; set; }
    public DateTime Updatetime { get; set; }
    public int Rank { get; set; }

    public string ToPlgString() => NameSign;

    public override string ToString() => ToPlgString();

    public PluginBaseInfo ToPluginBaseInfo() => new()
    {
        Name = Name,
        NameSign = NameSign,
        Version = LastVersion ?? string.Empty,
        Description = Description ?? DescriptionShort ?? string.Empty,
        Dependencies = []
    };
}
