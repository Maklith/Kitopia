using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Services.Downloads;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.Utils;
using Kitopia.Feature.Downloads;
using Newtonsoft.Json;
using NuGet.Versioning;
using PluginCore;
using Serilog;

namespace Kitopia.Desktop.Features.Services.Plugin;

public class PluginNetworkService
{
    private const string PluginApiPath = "api/v1/plugin";
    private static readonly TimeSpan AvatarCacheDuration = TimeSpan.FromDays(1);
    private static readonly ILogger Logger = LogManager.Logger.ForContext<PluginNetworkService>();

    internal static HttpRequestMessage CreateAuthorizedGetRequest(string path, IAccountService? account)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, GetPluginApiUrl(path));
        var token = account?.CurrentToken;
        if (!string.IsNullOrWhiteSpace(token))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        return request;
    }

    public static readonly HttpClient HttpClient = new(new HttpClientHandler
    {
#if DEBUG
        ServerCertificateCustomValidationCallback = (message, cert, chain, errors) =>
        {
            if (message.RequestUri?.IsLoopback == true)
            {
                return true;
            }
            return errors == System.Net.Security.SslPolicyErrors.None;
        }
#endif
    })
    {
        DefaultRequestHeaders =
        {
            { "User-Agent", $"Kitopia/{ConfigManger.Version}" }
        }
    };

    private static readonly RequestCache<OnlinePluginInfo> OnlinePluginInfoCache = new(256, TimeSpan.FromMinutes(5),
        static sign => GetPluginDataAsync<OnlinePluginInfo>(Uri.EscapeDataString(sign), CancellationToken.None));
    private static readonly RequestCache<byte[]> PluginAvatarCache = new(64, AvatarCacheDuration,
        static sign => FetchPluginAvatarAsync(sign, HttpClient, DesktopDownloads.Account));
    private static readonly RequestCache<byte[]> AuthorAvatarCache = new(64, AvatarCacheDuration, FetchAuthorAvatarAsync);

    public static Task<OnlinePluginInfo?> GetOnlinePluginInfo(
        string pluginSignName,
        CancellationToken cancellationToken = default) => OnlinePluginInfoCache.GetAsync(pluginSignName, cancellationToken);

    public static async Task<PluginPage?> GetPluginsAsync(
        int page = 1,
        int pageSize = 12,
        string? query = null,
        string? platform = null,
        CancellationToken cancellationToken = default, IAccountService? account = null, HttpClient? client = null)
    {
        var queryParams = new List<string>
        {
            $"page={page}",
            $"pageSize={pageSize}"
        };

        if (!string.IsNullOrWhiteSpace(query))
        {
            queryParams.Add($"query={Uri.EscapeDataString(query.Trim())}");
        }

        if (!string.IsNullOrWhiteSpace(platform))
        {
            queryParams.Add($"platform={Uri.EscapeDataString(platform.Trim().ToLowerInvariant())}");
        }

        var queryString = string.Join("&", queryParams);
        var pageResult = await GetPluginDataAsync<PluginPage>($"all?{queryString}", cancellationToken, client, account);
        cancellationToken.ThrowIfCancellationRequested();
        if (pageResult?.Items is { Count: > 0 } items)
        {
            foreach (var plugin in items)
            {
                OnlinePluginInfoCache.Publish(plugin.NameSign, plugin);
            }
        }

        return pageResult;
    }

    internal static async Task<PluginPackage> DownloadPackageAsync(
        string pluginSignName, string version, CancellationToken cancellationToken = default,
        Action<long, long?>? reportProgress = null, DownloadManager? manager = null, HttpClient? client = null)
    {
        manager ??= DesktopDownloads.Manager;
        var download = KitopiaPaths.GetTempFilePath($"plugin-{Guid.NewGuid():N}");
        var archive = Path.Combine(download, "package.zip");
        var staging = Path.Combine(KitopiaPaths.PluginsDirectory, $".staging-{Guid.NewGuid():N}");
        try
        {
            var manifest = await DownloadArchiveAsync(pluginSignName, version, archive, client ?? HttpClient,
                reportProgress, cancellationToken, manager);
            await using (var verifiedArchive = await manager.OpenVerifiedAsync(archive, manifest, cancellationToken))
                await Task.Run(() => ExtractPackageSafely(verifiedArchive, staging, cancellationToken), cancellationToken);

            var package = new PluginPackage(staging, pluginSignName, version);
            var avatarPath = Path.Combine(staging, "avatar.png");
            if (!File.Exists(avatarPath))
            {
                var avatar = client is null ? await GetAvatarBytesAsync(pluginSignName, cancellationToken)
                    : await FetchPluginAvatarAsync(pluginSignName, client, manager.Account).WaitAsync(cancellationToken);
                if (avatar is not null) await File.WriteAllBytesAsync(avatarPath, avatar, cancellationToken);
            }
            cancellationToken.ThrowIfCancellationRequested();
            return package;
        }
        catch
        {
            DownloadManager.TryDeleteTemporary(staging, directory: true);
            throw;
        }
        finally
        {
            DownloadManager.TryDeleteTemporary(download, directory: true);
        }
    }

    internal static async Task<ArtifactManifest> DownloadArchiveAsync(string pluginSignName, string version, string archive,
        HttpClient client, Action<long, long?>? reportProgress, CancellationToken cancellationToken,
        DownloadManager? manager = null)
    {
        PluginDiscoveryService.ValidatePluginSign(pluginSignName);
        var rid = GetCurrentRuntimeIdentifier();
        manager ??= DesktopDownloads.Manager;
        using var request = CreateAuthorizedGetRequest(
            $"manifest/{rid}/{Uri.EscapeDataString(pluginSignName)}/{Uri.EscapeDataString(version)}", manager.Account);
        try
        {
            var manifest = await manager.GetManifestAsync(client, request, "plugin", cancellationToken)
                ?? throw new InvalidDataException("插件清单请求没有返回签名清单。");
            if (manifest.NameSign != pluginSignName || manifest.Version != version || manifest.RuntimeIdentifier != rid)
                throw new InvalidDataException("插件签名清单与下载请求不一致。");
            reportProgress?.Invoke(0, manifest.FileSize);
            await manager.DownloadAsync(client, manifest, archive, reportProgress, cancellationToken);
            return manifest;
        }
        catch (HttpRequestException exception) when (exception.StatusCode == HttpStatusCode.Unauthorized)
        {
            HandlePossibleUnauthorized(HttpStatusCode.Unauthorized, request, manager.Account);
            throw;
        }
    }

    private static void ExtractPackageSafely(Stream archiveStream, string destination, CancellationToken cancellationToken)
    {
        // Allow bundled native runtimes and model shards while bounding actual output, including ZIP64 entries.
        const long maximumExpandedBytes = 4L * 1024 * 1024 * 1024;
        const int maximumEntries = 10_000;
        var root = Directory.CreateDirectory(destination).FullName + Path.DirectorySeparatorChar;
        using var archive = new ZipArchive(archiveStream, ZipArchiveMode.Read, leaveOpen: true);
        if (archive.Entries.Count > maximumEntries) throw new InvalidDataException("插件压缩包包含过多文件。");
        long expandedBytes = 0;
        var buffer = new byte[81920];
        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = entry.FullName.Replace('\\', '/');
            var isDirectory = name.EndsWith('/');
            var relativePath = isDirectory ? name[..^1] : name;
            if (relativePath.Length > 1024 || relativePath.Contains(':') ||
                relativePath.Split('/').Any(segment => segment.Length == 0 || segment.EndsWith('.') || segment.EndsWith(' ')) ||
                (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0 ||
                (entry.ExternalAttributes >> 16 & 0xF000) is not (0 or 0x4000 or 0x8000))
                throw new InvalidDataException("插件压缩包包含不安全路径。");
            var path = Path.GetFullPath(relativePath, root);
            if (!path.StartsWith(root, StringComparison.Ordinal))
                throw new InvalidDataException("插件压缩包路径越界。");
            if (entry.Length < 0 || entry.Length > maximumExpandedBytes - expandedBytes)
                throw new InvalidDataException("插件解压内容超过大小限制。");
            expandedBytes += entry.Length;
            if (isDirectory)
            {
                if (entry.Length != 0) throw new InvalidDataException("插件压缩包目录条目长度无效。");
                Directory.CreateDirectory(path);
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var input = entry.Open();
            using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            long copied = 0;
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) != 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                copied += read;
                if (copied > entry.Length)
                    throw new InvalidDataException("插件压缩包条目超出声明大小。");
                output.Write(buffer, 0, read);
            }
            if (copied != entry.Length) throw new InvalidDataException("插件压缩包条目长度无效。");
        }
    }

    public static Task<byte[]?> GetAvatarBytesAsync(
        string pluginSignName,
        CancellationToken cancellationToken = default) => PluginAvatarCache.GetAsync(pluginSignName, cancellationToken);

    public static async Task<string?> GetAuthorNameAsync(int authorId, CancellationToken cancellationToken = default)
    {
        try
        {
            using var request = new HttpRequestMessage
            {
                RequestUri = new Uri($"{ConfigManger.ApiUrl}/api/v1/user/baseInfo"),
                Method = HttpMethod.Get
            };
            request.Headers.Add("id", authorId.ToString());
            using var response = await HttpClient.SendAsync(request, cancellationToken);
            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            var apiResponse = JsonConvert.DeserializeObject<PluginApiResponse<UserBaseInfo>>(content);
            return apiResponse is { Flag: true } ? apiResponse.Data?.UserName : null;
        }
        catch (Exception exception)
        {
            Logger.Error(exception, "获取作者信息错误");
            return null;
        }
    }

    public static Task<byte[]?> GetAuthorAvatarBytesAsync(
        string userName,
        CancellationToken cancellationToken = default) => string.IsNullOrWhiteSpace(userName)
        ? Task.FromResult<byte[]?>(null)
        : AuthorAvatarCache.GetAsync(userName.Trim(), cancellationToken);

    internal static async Task<byte[]?> FetchPluginAvatarAsync(string pluginSignName, HttpClient client,
        IAccountService? account = null)
    {
        try
        {
            using var request = CreateAuthorizedGetRequest($"avatar?namesign={Uri.EscapeDataString(pluginSignName)}", account);
            using var response = await client.SendAsync(request, CancellationToken.None);
            if (response.StatusCode == HttpStatusCode.NotFound) return null;
            if (!response.IsSuccessStatusCode)
            {
                HandlePossibleUnauthorized(response.StatusCode, request, account);
                Logger.Warning("插件图标请求失败: {StatusCode} {Plugin}", response.StatusCode, pluginSignName);
                return null;
            }

            return await response.Content.ReadAsByteArrayAsync(CancellationToken.None);
        }
        catch (Exception exception)
        {
            Logger.Error(exception, "获取插件图标错误");
            return null;
        }
    }

    private static async Task<byte[]?> FetchAuthorAvatarAsync(string userName)
    {
        try
        {
            var url = $"{ConfigManger.ApiUrl}/api/v1/user/avatar/{Uri.EscapeDataString(userName)}";
            using var response = await HttpClient.GetAsync(url, CancellationToken.None);
            if (!response.IsSuccessStatusCode) return null;

            return await response.Content.ReadAsByteArrayAsync(CancellationToken.None);
        }
        catch (Exception exception)
        {
            Logger.Error(exception, "获取作者头像错误");
            return null;
        }
    }

    public static Task<string?> GetLatestVersionAsync(
        string pluginSignName,
        CancellationToken cancellationToken = default) =>
        GetLatestCompatibleVersionAsync(pluginSignName, GetCurrentRuntimeIdentifier(), HttpClient, cancellationToken);

    internal static async Task<string?> GetLatestCompatibleVersionAsync(
        string pluginSignName,
        string runtimeIdentifier,
        HttpClient client,
        CancellationToken cancellationToken = default)
    {
        var versions = await GetAvailableVersionsForRuntimeAsync(
            pluginSignName, runtimeIdentifier, client, cancellationToken);
        return SelectLatestCompatibleVersion(versions, runtimeIdentifier);
    }

    internal static string? SelectLatestCompatibleVersion(
        IEnumerable<VersionDetail>? versions,
        string? currentRuntimeIdentifier = null)
    {
        if (versions is null)
        {
            return null;
        }

        var rid = string.IsNullOrWhiteSpace(currentRuntimeIdentifier)
            ? GetCurrentRuntimeIdentifier()
            : currentRuntimeIdentifier;

        string? latest = null;
        string? legacyLatest = null;
        var hasCompatibilityData = false;
        foreach (var item in versions)
        {
            if (!item.CanDownload || !SupportsRuntimeIdentifier(item.AvailablePlatforms, rid) ||
                !NuGetVersion.TryParse(item.Version, out _)) continue;

            // Only old servers omit this field altogether. An explicit unknown is for manual verification.
            if (item.CompatibilityByPlatform is null)
            {
                if (legacyLatest is null || PluginDependencyService.IsVersionNewer(item.Version, legacyLatest))
                    legacyLatest = item.Version;
                continue;
            }

            hasCompatibilityData = true;
            if (item.GetCompatibility(rid)?.SupportsHost == true &&
                (latest is null || PluginDependencyService.IsVersionNewer(item.Version, latest)))
                latest = item.Version;
        }

        return hasCompatibilityData ? latest : legacyLatest;
    }

    internal static VersionDetail? SelectInstallCandidate(IReadOnlyList<VersionDetail> versions, string? requestedVersion = null)
    {
        var version = string.IsNullOrWhiteSpace(requestedVersion)
            ? SelectLatestCompatibleVersion(versions)
            : requestedVersion;
        return version is null ? null : versions.FirstOrDefault(item =>
            string.Equals(item.Version, version, StringComparison.Ordinal) && item.CanInstallOnCurrentPlatform);
    }

    public static Task<List<VersionDetail>?> GetAvailableVersionsAsync(
        string pluginSignName,
        CancellationToken cancellationToken = default) =>
        GetAvailableVersionsForRuntimeAsync(pluginSignName, GetCurrentRuntimeIdentifier(), HttpClient, cancellationToken);

    private static Task<List<VersionDetail>?> GetAvailableVersionsForRuntimeAsync(
        string pluginSignName,
        string runtimeIdentifier,
        HttpClient client,
        CancellationToken cancellationToken) =>
        GetPluginDataAsync<List<VersionDetail>>(
            $"versions/{Uri.EscapeDataString(runtimeIdentifier)}/{Uri.EscapeDataString(pluginSignName)}",
            cancellationToken,
            client);

    public static async Task<List<VersionDetail>?> GetVersionDetailsAsync(
        string pluginSignName,
        string? version = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var history = await GetPluginDataAsync<List<VersionDetail>>(
                $"history/{Uri.EscapeDataString(pluginSignName)}",
                cancellationToken);
            if (history is { Count: > 0 })
            {
                return history;
            }

            version ??= await GetLatestVersionAsync(pluginSignName, cancellationToken);
            if (string.IsNullOrWhiteSpace(version))
            {
                return null;
            }

            var releases = await GetPluginDataAsync<List<VersionDetail>>(
                $"detail/{Uri.EscapeDataString(pluginSignName)}/{Uri.EscapeDataString(version)}?allBeforeThisVersion=true",
                cancellationToken);
            releases?.Reverse();
            return releases;
        }
        catch (Exception exception)
        {
            Logger.Error(exception, "获取版本详情错误");
            return null;
        }
    }

    private static async Task<T?> GetPluginDataAsync<T>(
        string path,
        CancellationToken cancellationToken,
        HttpClient? client = null, IAccountService? account = null)
    {
        try
        {
            account ??= DesktopDownloads.Account;
            using var request = CreateAuthorizedGetRequest(path, account);
            using var response = await (client ?? HttpClient).SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                HandlePossibleUnauthorized(response.StatusCode, request, account);
                Logger.Warning("插件接口请求失败: {StatusCode} {Path}", response.StatusCode, path);
                return default;
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            var apiResponse = JsonConvert.DeserializeObject<PluginApiResponse<T>>(content);
            return apiResponse is { Flag: true } ? apiResponse.Data : default;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            Logger.Error(exception, "请求插件接口错误: {Path}", path);
            return default;
        }
    }

    private static void HandlePossibleUnauthorized(HttpStatusCode statusCode, HttpRequestMessage request,
        IAccountService? account)
    {
        if (statusCode == HttpStatusCode.Unauthorized && account?.CurrentToken is { Length: > 0 } token &&
            request.Headers.Authorization?.Parameter == token)
            _ = account.RefreshUserInfoAsync();
    }

    private static string GetPluginApiUrl(string path) => $"{ConfigManger.ApiUrl}/{PluginApiPath}/{path}";

    internal sealed class RequestCache<T>(int capacity, TimeSpan lifetime, Func<string, Task<T?>> fetch) where T : class
    {
        private readonly OrderedDictionary<string, (T Value, DateTimeOffset ExpiresAt)> _entries = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Lazy<Task<T?>>> _pending = new(StringComparer.OrdinalIgnoreCase);

        internal Task<T?> GetAsync(string name, CancellationToken cancellationToken = default)
        {
            var key = name.Trim();
            Lazy<Task<T?>> request;
            lock (_entries)
            {
                if (_entries.TryGetValue(key, out var cached))
                {
                    if (cached.ExpiresAt > DateTimeOffset.UtcNow) return Task.FromResult<T?>(cached.Value);
                    _entries.Remove(key);
                }
                // Register before starting: even a synchronous response must remove its own pending entry.
                if (!_pending.TryGetValue(key, out request!))
                    _pending.Add(key, request = new(() => FetchAsync(name, key)));
            }
            return request.Value.WaitAsync(cancellationToken);
        }

        private async Task<T?> FetchAsync(string name, string key)
        {
            try
            {
                var value = await fetch(name).ConfigureAwait(false);
                if (value is not null) Publish(key, value);
                return value;
            }
            finally
            {
                lock (_entries) _pending.Remove(key);
            }
        }

        internal void Publish(string name, T value)
        {
            // Each avatar cache owns at most 64 × 512 KiB. Larger responses still reach the caller.
            if (value is byte[] { Length: 0 or > 512 * 1024 }) return;
            var key = name.Trim();
            lock (_entries)
            {
                _entries.Remove(key);
                if (_entries.Count == capacity) _entries.RemoveAt(0);
                _entries.Add(key, (value, DateTimeOffset.UtcNow.Add(lifetime)));
            }
        }
    }

    public static bool SupportsCurrentPlatform(IReadOnlyCollection<string>? availablePlatforms, bool allowEmpty = false) =>
        SupportsRuntimeIdentifier(availablePlatforms, GetCurrentRuntimeIdentifier(), allowEmpty);

    public static string GetCurrentRuntimeIdentifier() => GetRuntimeIdentifier(
        OperatingSystem.IsWindows(),
        OperatingSystem.IsMacOS(),
        OperatingSystem.IsLinux(),
        System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture);

    internal static string GetRuntimeIdentifier(
        bool isWindows,
        bool isMacOS,
        bool isLinux,
        System.Runtime.InteropServices.Architecture architecture)
    {
        var arch = architecture == System.Runtime.InteropServices.Architecture.Arm64 ? "arm64" : "x64";
        if (isWindows)
        {
            return $"win-{arch}";
        }

        if (isMacOS)
        {
            return $"osx-{arch}";
        }

        return isLinux ? $"linux-{arch}" : $"linux-{arch}";
    }

    internal static string? NormalizePlatformIdentifier(string? platform)
    {
        if (string.IsNullOrWhiteSpace(platform))
        {
            return null;
        }

        return platform.Trim().ToLowerInvariant() switch
        {
            "1" or "win" or "windows" or "win-x64" or "windows-x64" => "win-x64",
            "4" or "win-arm64" or "windows-arm64" => "win-arm64",
            "2" or "osx" or "mac" or "macos" or "osx-x64" or "macos-x64" => "osx-x64",
            "5" or "osx-arm64" or "macos-arm64" => "osx-arm64",
            "3" or "linux" or "linux-x64" => "linux-x64",
            "6" or "linux-arm64" => "linux-arm64",
            var other => other
        };
    }

    internal static bool SupportsRuntimeIdentifier(
        IReadOnlyCollection<string>? platforms,
        string currentRuntimeIdentifier,
        bool allowEmpty = false)
    {
        if (platforms is null || platforms.Count == 0)
        {
            return allowEmpty;
        }

        var normalizedCurrent = NormalizePlatformIdentifier(currentRuntimeIdentifier)
            ?? currentRuntimeIdentifier.Trim().ToLowerInvariant();
        var hasEntries = false;
        foreach (var platform in platforms)
        {
            var normalized = NormalizePlatformIdentifier(platform);
            if (normalized is null)
            {
                continue;
            }

            hasEntries = true;
            if (string.Equals(normalized, normalizedCurrent, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return !hasEntries && allowEmpty;
    }
}
