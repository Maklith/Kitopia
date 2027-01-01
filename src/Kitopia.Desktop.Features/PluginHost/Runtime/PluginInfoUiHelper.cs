using Kitopia.Feature.Localization;
using System.ComponentModel.DataAnnotations;
using System.Threading.RateLimiting;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Messaging;
using NuGet.Versioning;
using PluginCore;
using Polly;
using Polly.Retry;
using Serilog;
using Kitopia.Desktop.Features.ViewModel.Pages.plugin;

namespace Kitopia.Desktop.Features.Services.Plugin;

public class PluginsReloaded
{
}

public sealed record PluginBadgeItem(string Text, bool IsTag, string? TagName = null);

public partial class PluginInfoUiHelper : ObservableObject, IDisposable
{
    private static ILogger Logger = LogManager.Logger.ForContext<PluginInfoUiHelper>();

    private static readonly ResiliencePipeline ResiliencePipeline = new ResiliencePipelineBuilder()
        .AddConcurrencyLimiter(new ConcurrencyLimiterOptions
        {
            PermitLimit = 5,
            QueueLimit = int.MaxValue
        })
        .AddRetry(
            new RetryStrategyOptions
            {
                ShouldHandle = new PredicateBuilder().Handle<Exception>(exception =>
                {
                    Logger.Error(exception, "错误");
                    return false;
                }),
                Delay = TimeSpan.FromSeconds(1),
                MaxRetryAttempts = 5,
                BackoffType = DelayBackoffType.Linear,
                UseJitter = true
            }).Build();

    public PluginInfoUiHelper()
    {
        WeakReferenceMessenger.Default.Register<PluginsReloaded>(this, static (recipient, _) =>
        {
            var item = (PluginInfoUiHelper)recipient;
            item.PluginLocalInfo = PluginManager.GetPluginLocalInfoByPlgStr(item.PluginBaseInfo.NameSign);
            if (item.PluginLocalInfo is { } local) item.PluginBaseInfo = local.PluginBaseInfo;
            item.ResetUpdateCheck();
            item.OnPropertyChanged(nameof(PluginLocalInfo));
            item.OnPropertyChanged(nameof(Version));
            item.OnPropertyChanged(nameof(DescriptionShort));
            item.OnPropertyChanged(nameof(InLocal));
            item.OnPropertyChanged(nameof(CanRemove));
            item.OnPropertyChanged(nameof(CanSwitch));
        });
        WeakReferenceMessenger.Default.Register<PluginDownloadProgress>(this, static (recipient, progress) =>
        {
            var item = (PluginInfoUiHelper)recipient;
            if (!string.Equals(item.PluginBaseInfo.NameSign, progress.PluginInfo.NameSign, StringComparison.OrdinalIgnoreCase)) return;
            if (item.PluginLocalInfo is null) item.PluginBaseInfo = progress.PluginInfo;
            item.OnPropertyChanged(nameof(Download));
            item.OnPropertyChanged(nameof(IsDownloading));
            item.OnPropertyChanged(nameof(Version));
            item.OnPropertyChanged(nameof(DescriptionShort));
            item.OnPropertyChanged(nameof(CanUpdate));
            item.OnPropertyChanged(nameof(CanRemove));
            item.OnPropertyChanged(nameof(CanSwitch));
        });
    }

    private bool _disposed;

    private CancellationTokenSource _cancellationTokenSource = new();
    private PluginBaseInfo _pluginBaseInfo;
    public IReadOnlyList<PluginDependencyViewModel> OptionalDependencies { get; private set; } = [];
    public bool HasOptionalDependencies => OptionalDependencies.Count > 0;
    public PluginBaseInfo PluginBaseInfo
    {
        get => _pluginBaseInfo;
        set
        {
            // PluginBaseInfo equality compares only NameSign, not updated metadata.
            var previousSign = _pluginBaseInfo.NameSign;
            _pluginBaseInfo = value;
            if (previousSign is not null && !string.Equals(previousSign, value.NameSign, StringComparison.OrdinalIgnoreCase))
            {
                if (PluginLocalInfo?.PluginBaseInfo.NameSign == previousSign) PluginLocalInfo = null;
                ResetUpdateCheck();
                VersionDetails = null;
            }
            var dependencies = value.OptionalDependencies ?? [];
            if (OptionalDependencies.Count != dependencies.Count || OptionalDependencies.Any(item =>
                    !dependencies.TryGetValue(item.NameSign, out var range) || range != item.VersionRange ||
                    (value.OptionalDependencyDescriptions?.GetValueOrDefault(item.NameSign) ?? "lang.kitopia.plugins.optional_dependency_description") != item.Description))
            {
                foreach (var item in OptionalDependencies) item.Dispose();
                OptionalDependencies = dependencies.Select(dependency => new PluginDependencyViewModel(
                    dependency.Key, dependency.Value,
                    value.OptionalDependencyDescriptions?.GetValueOrDefault(dependency.Key) ?? "lang.kitopia.plugins.optional_dependency_description")).ToArray();
                OnPropertyChanged(nameof(OptionalDependencies));
                OnPropertyChanged(nameof(HasOptionalDependencies));
            }
            OnPropertyChanged();
        }
    }

    public PluginDownloadProgress? Download => PluginManager.Downloads.GetValueOrDefault(PluginBaseInfo.NameSign);
    public bool IsDownloading => Download is not null;

    private Bitmap? _icon;

    public Bitmap? Icon
    {
        get
        {
            if (_icon is null)
                lock (_cancellationTokenSource)
                {
                    if (_cancellationTokenSource.IsCancellationRequested) return null;
                    ResiliencePipeline.ExecuteAsync(GetIcon, _cancellationTokenSource.Token);
                }

            return _icon;
        }
        set => SetProperty(ref _icon, value);
    }

    private async ValueTask GetIcon(CancellationToken cts)
    {
        if (OnlinePluginInfo is not null || IsDownloading)
        {
            var bytes = await PluginNetworkService.GetAvatarBytesAsync(PluginBaseInfo.NameSign, cts);
            if (bytes != null)
                Icon = new Bitmap(new MemoryStream(bytes));
        }

        if (PluginLocalInfo is not null)
        {
            if (!File.Exists($"{PluginLocalInfo.Path}avatar.png"))
            {
                var bytes = await PluginNetworkService.GetAvatarBytesAsync(PluginBaseInfo.NameSign, cts);
                if (bytes != null)
                {
                    // Assuming we still want to save it locally if fetched
                    try 
                    {
                        await File.WriteAllBytesAsync($"{PluginLocalInfo.Path}avatar.png", bytes, cts);
                        Icon = new Bitmap(new MemoryStream(bytes));
                    }
                    catch (Exception ex)
                    {
                        Logger.Error(ex, "保存插件图标失败");
                        // Still show it even if save failed
                        Icon = new Bitmap(new MemoryStream(bytes));
                    }
                }
            }
            else
            {
                Icon = new Bitmap($"{PluginLocalInfo.Path}avatar.png");
            }
        }
    }

    private async ValueTask GetAuthorName(CancellationToken cts)
    {
        if (OnlinePluginInfo is not null)
        {
            if (!string.IsNullOrWhiteSpace(OnlinePluginInfo.AuthorNickname))
            {
                AuthorName = OnlinePluginInfo.AuthorNickname;
                return;
            }
            if (!string.IsNullOrWhiteSpace(OnlinePluginInfo.AuthorUserName))
            {
                AuthorName = OnlinePluginInfo.AuthorUserName;
                return;
            }
        }

        OnlinePluginInfo ??= await PluginNetworkService.GetOnlinePluginInfo(PluginBaseInfo.NameSign, cts);
        if (OnlinePluginInfo is not null)
        {
            if (!string.IsNullOrWhiteSpace(OnlinePluginInfo.AuthorNickname))
            {
                AuthorName = OnlinePluginInfo.AuthorNickname;
            }
            else if (!string.IsNullOrWhiteSpace(OnlinePluginInfo.AuthorUserName))
            {
                AuthorName = OnlinePluginInfo.AuthorUserName;
            }
            else
            {
                AuthorName = await PluginNetworkService.GetAuthorNameAsync(OnlinePluginInfo.AuthorId, cts);
            }
        }
    }

    private string? _authorName;

    public string? AuthorName
    {
        set
        {
            if (SetProperty(ref _authorName, value))
            {
                OnPropertyChanged(nameof(AuthorInitial));
            }
        }
        get
        {
            if (_authorName is null)
            {
                if (OnlinePluginInfo != null)
                {
                    if (!string.IsNullOrWhiteSpace(OnlinePluginInfo.AuthorNickname))
                    {
                        _authorName = OnlinePluginInfo.AuthorNickname;
                        return _authorName;
                    }
                    if (!string.IsNullOrWhiteSpace(OnlinePluginInfo.AuthorUserName))
                    {
                        _authorName = OnlinePluginInfo.AuthorUserName;
                        return _authorName;
                    }
                }

                lock (_cancellationTokenSource)
                {
                    if (_cancellationTokenSource.IsCancellationRequested) return null;
                    ResiliencePipeline.ExecuteAsync(GetAuthorName, _cancellationTokenSource.Token);
                }
            }

            return _authorName;
        }
    }

    public string AuthorInitial =>
        string.IsNullOrWhiteSpace(AuthorName)
            ? "作"
            : AuthorName[..1].ToUpperInvariant();

    public string PluginInitial =>
        string.IsNullOrWhiteSpace(PluginBaseInfo.Name)
            ? "?"
            : PluginBaseInfo.Name[..1].ToUpperInvariant();

    private Bitmap? _authorAvatar;

    public Bitmap? AuthorAvatar
    {
        get
        {
            if (_authorAvatar is null)
            {
                lock (_cancellationTokenSource)
                {
                    if (_cancellationTokenSource.IsCancellationRequested) return null;
                    ResiliencePipeline.ExecuteAsync(GetAuthorAvatar, _cancellationTokenSource.Token);
                }
            }

            return _authorAvatar;
        }
        set => SetProperty(ref _authorAvatar, value);
    }

    private async ValueTask GetAuthorAvatar(CancellationToken cts)
    {
        var userName = OnlinePluginInfo?.AuthorUserName;
        if (string.IsNullOrWhiteSpace(userName))
        {
            OnlinePluginInfo ??= await PluginNetworkService.GetOnlinePluginInfo(PluginBaseInfo.NameSign, cts);
            userName = OnlinePluginInfo?.AuthorUserName;
        }

        if (!string.IsNullOrWhiteSpace(userName))
        {
            var bytes = await PluginNetworkService.GetAuthorAvatarBytesAsync(userName, cts);
            if (bytes != null)
            {
                AuthorAvatar = new Bitmap(new MemoryStream(bytes));
            }
        }
    }

    public string PublicationStatusText =>
        OnlinePluginInfo?.PublicationStatus switch
        {
            1 => "待公开",
            0 => "私有",
            _ => "公开"
        };

    public IReadOnlyList<string> DisplayPlatforms
    {
        get
        {
            var list = OnlinePluginInfo?.AvailablePlatforms is { Count: > 0 } p
                ? p
                : OnlinePluginInfo?.SupportSystems;

            if (list is { Count: > 0 })
            {
                return list.Select(FormatPlatformName).Distinct().ToList();
            }

            return [];
        }
    }

    public static string FormatPlatformName(string platform) =>
        PluginNetworkService.NormalizePlatformIdentifier(platform) switch
        {
            "win-x64" => "Windows x64",
            "win-arm64" => "Windows ARM64",
            "osx-x64" => "macOS x64",
            "osx-arm64" => "macOS ARM64",
            "linux-x64" => "Linux x64",
            "linux-arm64" => "Linux ARM64",
            null => string.Empty,
            _ => platform.Trim()
        };

    public string AuthorHandle =>
        !string.IsNullOrWhiteSpace(OnlinePluginInfo?.AuthorUserName)
            ? $"@{OnlinePluginInfo.AuthorUserName}"
            : string.Empty;

    public string? AuthorUserName => OnlinePluginInfo?.AuthorUserName;

    public IReadOnlyList<PluginTag> Tags
    {
        get
        {
            if (IsLocal && _onlinePluginInfo == null)
            {
                lock (_cancellationTokenSource)
                {
                    if (!_cancellationTokenSource.IsCancellationRequested)
                    {
                        ResiliencePipeline.ExecuteAsync(EnsureOnlineInfoAsync, _cancellationTokenSource.Token);
                    }
                }
            }
            return OnlinePluginInfo?.Tags ?? [];
        }
    }

    public bool HasTags => Tags.Count > 0;

    public IReadOnlyList<PluginBadgeItem> Badges
    {
        get
        {
            if (IsLocal && _onlinePluginInfo == null)
            {
                lock (_cancellationTokenSource)
                {
                    if (!_cancellationTokenSource.IsCancellationRequested)
                    {
                        ResiliencePipeline.ExecuteAsync(EnsureOnlineInfoAsync, _cancellationTokenSource.Token);
                    }
                }
            }

            var list = new List<PluginBadgeItem>();
            foreach (var platform in DisplayPlatforms)
            {
                list.Add(new PluginBadgeItem(platform, false));
            }
            foreach (var tag in Tags)
            {
                if (!string.IsNullOrWhiteSpace(tag.Name))
                {
                    list.Add(new PluginBadgeItem($"#{tag.Name}", true, tag.Name));
                }
            }
            return list;
        }
    }

    private async ValueTask EnsureOnlineInfoAsync(CancellationToken cts)
    {
        if (_onlinePluginInfo is null)
        {
            OnlinePluginInfo = await PluginNetworkService.GetOnlinePluginInfo(PluginBaseInfo.NameSign, cts);
        }
    }

    public long DownloadCounts => OnlinePluginInfo?.DownloadCounts ?? 0;

    public string VersionAndDateText
    {
        get
        {
            var version = !string.IsNullOrWhiteSpace(Version) ? $"v{Version}" : "—";
            if (OnlinePluginInfo is { Updatetime: var time } && time != default)
            {
                return $"{version} · {time:M月d日}";
            }
            return version;
        }
    }

    public string DownloadCountText => Lang.Format("lang.kitopia.messages.value_downloads", DownloadCounts);

    public double AverageRating => OnlinePluginInfo?.AverageRating ?? 0;
    public int RatingCount => OnlinePluginInfo?.RatingCount ?? 0;
    public bool HasRatings => RatingCount > 0;
    public string RatingScoreText => HasRatings ? AverageRating.ToString("F1") : string.Empty;
    public string RatingDisplayText => HasRatings ? Lang.Format("lang.kitopia.messages.value_value_ratings", AverageRating, RatingCount) : "暂无评分";
    public string RatingStar => HasRatings ? "★" : "☆";

    public bool InLocal => PluginManager.GetPluginLocalInfoByPlgStr(PluginBaseInfo.NameSign) is not null;
    public bool IsHostBundled => PluginReleaseRules.IsHostBundled(PluginBaseInfo.NameSign);
    public bool CanRemove => !IsHostBundled && InLocal && !IsDownloading;
    public bool CanSwitch => !IsHostBundled && InLocal && !IsDownloading;
    public PluginLocalInfo? PluginLocalInfo { get; set; }

    private OnlinePluginInfo? _onlinePluginInfo;
    public OnlinePluginInfo? OnlinePluginInfo
    {
        get => _onlinePluginInfo;
        set
        {
            if (SetProperty(ref _onlinePluginInfo, value))
            {
                OnPropertyChanged(nameof(Tags));
                OnPropertyChanged(nameof(HasTags));
                OnPropertyChanged(nameof(DisplayPlatforms));
                OnPropertyChanged(nameof(Badges));
                OnPropertyChanged(nameof(PublicationStatusText));
                OnPropertyChanged(nameof(DownloadCounts));
                OnPropertyChanged(nameof(DownloadCountText));
                OnPropertyChanged(nameof(VersionAndDateText));
                OnPropertyChanged(nameof(AverageRating));
                OnPropertyChanged(nameof(RatingCount));
                OnPropertyChanged(nameof(HasRatings));
                OnPropertyChanged(nameof(RatingScoreText));
                OnPropertyChanged(nameof(RatingDisplayText));
                OnPropertyChanged(nameof(RatingStar));
            }
        }
    }
    [Required] public bool IsLocal { get; init; }

    private bool? _canUpdate;
    private Task<string?>? _updateRequest;
    internal Func<string, CancellationToken, Task<string?>> FetchLatestVersion { get; init; } =
        PluginNetworkService.GetLatestVersionAsync;

    private void ResetUpdateCheck()
    {
        lock (_cancellationTokenSource)
        {
            _updateRequest = null;
            _canUpdate = null;
            CanUpdateVersion = null;
        }
        OnPropertyChanged(nameof(CanUpdate));
    }

    public bool? CanUpdate
    {
        get
        {
            lock (_cancellationTokenSource)
            {
                if (_disposed || (IsHostBundled && !PluginReleaseRules.IsBundledPluginUpdateAllowed(PluginBaseInfo.NameSign)) ||
                    IsDownloading) return false;
                if (_canUpdate is null && _updateRequest is null)
                    _ = CheckCanUpdate(_cancellationTokenSource.Token);
                return _canUpdate;
            }
        }
        set
        {
            lock (_cancellationTokenSource)
            {
                _updateRequest = null;
                SetProperty(ref _canUpdate, value);
            }
        }
    }

    public async ValueTask CheckCanUpdate(CancellationToken cts)
    {
        if (_disposed || cts.IsCancellationRequested) return;
        var sign = PluginBaseInfo.NameSign;
        var local = PluginLocalInfo ??= PluginManager.GetPluginLocalInfoByPlgStr(sign);
        if (local is null)
        {
            CanUpdate = false;
            CanUpdateVersion = null;
            return;
        }

        var request = _updateRequest = ResiliencePipeline.ExecuteAsync<string?>(
            async token => await FetchLatestVersion(sign, token), cts).AsTask();
        string? latestVersion = null;
        try
        {
            latestVersion = await request;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception exception)
        {
            Logger.Error(exception, "检查插件 {NameSign} 更新失败", sign);
        }

        lock (_cancellationTokenSource)
        {
            if (_updateRequest != request) return;
            _updateRequest = null;
            if (_disposed || cts.IsCancellationRequested || PluginLocalInfo != local) return;
            _canUpdate = !string.IsNullOrWhiteSpace(latestVersion) &&
                         PluginDependencyService.IsVersionNewer(latestVersion, local.PluginBaseInfo.Version);
            CanUpdateVersion = _canUpdate == true ? latestVersion : null;
        }
        OnPropertyChanged(nameof(CanUpdate));
    }

    [ObservableProperty] private string? _canUpdateVersion;

    public void Dispose()
    {
        lock (_cancellationTokenSource)
        {
            if (_disposed) return;
            _disposed = true;
            _updateRequest = null;
        }
        WeakReferenceMessenger.Default.UnregisterAll(this);
        foreach (var item in OptionalDependencies) item.Dispose();
        _cancellationTokenSource.Cancel();
        _icon?.Dispose();
        _authorAvatar?.Dispose();
    }

    public string DescriptionShort
    {
        get
        {
            var desc = IsLocal
                ? (PluginLocalInfo != null ? PluginLocalInfo.PluginBaseInfo.Description : PluginBaseInfo.Description)
                : (OnlinePluginInfo?.DescriptionShort ?? OnlinePluginInfo?.Description ?? string.Empty);
            return string.IsNullOrWhiteSpace(desc) ? "暂无简介" : desc.Trim();
        }
    }

    public string Version =>
        IsLocal ? (PluginLocalInfo?.PluginBaseInfo.Version ?? Download?.Version ?? PluginBaseInfo.Version) : (OnlinePluginInfo?.LastVersion ?? string.Empty);

    private string? _description;

    public string? Description
    {
        get
        {
            if (_description is null)
                lock (_cancellationTokenSource)
                {
                    if (_cancellationTokenSource.IsCancellationRequested) return null;
                    ResiliencePipeline.ExecuteAsync(GetDescription, _cancellationTokenSource.Token);
                }

            return _description;
        }
        set => SetProperty(ref _description, value);
    }

    private async ValueTask GetDescription(CancellationToken cts)
    {
        if (IsLocal && OnlinePluginInfo is null)
            OnlinePluginInfo = await PluginNetworkService.GetOnlinePluginInfo(PluginBaseInfo.NameSign, cts);

        if (OnlinePluginInfo is null)
        {
            Description = Lang.Get("lang.kitopia.plugin_not_found_on_the_server");
            return;
        }

        Description = OnlinePluginInfo.Description;
    }

    private List<VersionDetail>? _versionDetails;
    private IReadOnlyList<VersionDetail>? _timeline;
    private Task<List<VersionDetail>?>? _versionRequest;
    internal Func<string, string?, CancellationToken, Task<List<VersionDetail>?>> FetchVersionDetails { get; init; } =
        PluginNetworkService.GetVersionDetailsAsync;

    public List<VersionDetail>? VersionDetails
    {
        get
        {
            lock (_cancellationTokenSource)
            {
                if (!_disposed && _versionDetails is null && _versionRequest is null &&
                    !string.IsNullOrWhiteSpace(PluginBaseInfo.NameSign))
                    _ = LoadVersionDetailsAsync(PluginBaseInfo.NameSign);
                return _versionDetails;
            }
        }
        set
        {
            lock (_cancellationTokenSource)
            {
                _versionRequest = null;
                _timeline = null;
                _versionDetails = value;
            }
            OnPropertyChanged();
            OnPropertyChanged(nameof(TimelineVersionDetails));
        }
    }

    public IReadOnlyList<VersionDetail>? TimelineVersionDetails
    {
        get
        {
            lock (_cancellationTokenSource)
                return _timeline ??= VersionDetails is { } details ? BuildTimeline(details) : null;
        }
    }

    private static IReadOnlyList<VersionDetail> BuildTimeline(List<VersionDetail> details)
    {
        var timeline = details
            .GroupBy(detail => detail.Id)
            .Select(group =>
            {
                var events = group.OrderByDescending(detail => detail.Updatetime)
                    .ThenByDescending(detail => detail.AuditEntryId ?? 0).ToList();
                var current = events.FirstOrDefault(detail => detail.IsCurrent) ?? events[0];
                current.CreateTime = events.Min(detail => detail.CreateTime);
                current.Events = events.Where(detail => detail.AuditEntryId.HasValue).ToList();
                return current;
            })
            .OrderByDescending(detail => detail, VersionDetailComparer.Instance)
            .ToList();
        var candidate = PluginNetworkService.SelectInstallCandidate(timeline);
        foreach (var release in timeline)
            release.IsRecommended = release == candidate && release.CurrentPlatformCompatibility?.SupportsHost == true;
        return timeline;
    }

    private sealed class VersionDetailComparer : IComparer<VersionDetail>
    {
        public static VersionDetailComparer Instance { get; } = new();

        public int Compare(VersionDetail? left, VersionDetail? right)
        {
            if (ReferenceEquals(left, right)) return 0;
            if (left is null) return -1;
            if (right is null) return 1;
            if (NuGetVersion.TryParse(left.Version, out var leftVersion) &&
                NuGetVersion.TryParse(right.Version, out var rightVersion))
            {
                return VersionComparer.VersionRelease.Compare(leftVersion, rightVersion);
            }

            return StringComparer.OrdinalIgnoreCase.Compare(left.Version, right.Version);
        }
    }

    private async Task LoadVersionDetailsAsync(string sign)
    {
        var request = _versionRequest = ResiliencePipeline.ExecuteAsync<List<VersionDetail>?>(
            async token => await FetchVersionDetails(sign, null, token), _cancellationTokenSource.Token).AsTask();
        List<VersionDetail>? details = null;
        try
        {
            details = await request;
        }
        catch (OperationCanceledException) when (_disposed) { }
        catch (Exception exception)
        {
            Logger.Error(exception, "获取插件 {NameSign} 版本详情失败", sign);
        }

        lock (_cancellationTokenSource)
        {
            // A new plugin or an explicitly supplied history supersedes the pending response.
            if (_versionRequest != request) return;
            _versionRequest = null;
            if (_disposed || details is null) return;
            _versionDetails = details;
        }
        OnPropertyChanged(nameof(VersionDetails));
        OnPropertyChanged(nameof(TimelineVersionDetails));
    }
}
