using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Kitopia.Desktop.Abstractions.Shell;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.Services.Plugin;
using Kitopia.Desktop.Features.Utils;
using Kitopia.Feature.Localization;
using PluginCore.Notifications;
using Serilog;

namespace Kitopia.Desktop.Features.Services.Account;

public sealed class AccountService : IAccountService
{
    private static readonly ILogger Logger = LogManager.Logger.ForContext<AccountService>();
    private readonly HttpClient _httpClient;
    private readonly IConfigService _config;
    private readonly IDesktopShell? _shell;
    private readonly INotificationService? _notifications;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private sealed record PendingOAuthState(string State, string CodeVerifier, DateTimeOffset CreatedAt);
    private PendingOAuthState? _pending;

    public bool IsLoggedIn => CurrentUser != null && !string.IsNullOrWhiteSpace(CurrentToken);
    public UserInfo? CurrentUser { get; private set; }
    public string? CurrentToken { get; private set; }
    public event Action<UserInfo?>? UserStateChanged;
    public event Action? BrowserLoginFinished;

    public AccountService(IConfigService? config = null, IDesktopShell? shell = null,
        INotificationService? notifications = null, HttpClient? httpClient = null)
    {
        _config = config ?? new ConfigManger();
        _shell = shell;
        _notifications = notifications;
        _httpClient = httpClient ?? PluginNetworkService.HttpClient;
    }

    public Task InitializeAsync(CancellationToken cancellationToken = default) =>
        LoginWithTokenInternalAsync(null, null, cancellationToken);

    private void NotifyUserStateChanged()
    {
        foreach (var listener in Delegate.EnumerateInvocationList(UserStateChanged))
        {
            try { listener(CurrentUser); }
            catch (Exception error) { Logger.Warning(error, "账户状态通知失败"); }
        }
    }

    private void NotifyBrowserLoginFinished()
    {
        foreach (var listener in Delegate.EnumerateInvocationList(BrowserLoginFinished))
        {
            try { listener(); }
            catch (Exception error) { Logger.Warning(error, "浏览器登录结束通知失败"); }
        }
    }

    public Task<bool> LoginWithTokenAsync(string token, CancellationToken cancellationToken = default) =>
        string.IsNullOrWhiteSpace(token) ? Task.FromResult(false) : LoginWithTokenInternalAsync(token.Trim(), null, cancellationToken);

    private bool PersistToken(string token)
    {
        var config = _config.Config;
        var previous = config?.userToken;
        try
        {
            if (config is not null)
            {
                config.userToken = token;
                if (_config.TrySave(nameof(KitopiaConfig))) return true;
            }
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "保存账户配置失败");
        }

        // Never put a revoked credential back into memory, even if the disk is read-only.
        if (token.Length != 0 && config is not null) config.userToken = previous ?? string.Empty;
        Logger.Warning("账户配置未能持久化");
        _ = _notifications?.NotifyAsync(Lang.Get("lang.kitopia.configuration_error"),
            Lang.Get("lang.kitopia.messages.failed_to_save_the_configuration_recent_changes_may_not_be_written_check_the_logs"),
            NotificationSeverity.Error);
        return false;
    }

    private void ClearLocalSession(bool expired)
    {
        CurrentToken = null;
        CurrentUser = null;
        var saved = PersistToken(string.Empty);
        try { File.Delete(KitopiaPaths.UserAvatarPath); }
        catch (Exception ex) { Logger.Warning(ex, "删除本地头像缓存失败"); }
        NotifyUserStateChanged();
        if (expired)
            _ = _notifications?.NotifyAsync(Lang.Get("lang.kitopia.sign_in_failed"),
                Lang.Get("lang.kitopia.sign_in_to_your_kitopia_account"), NotificationSeverity.Error);
        else if (saved)
            _ = _notifications?.NotifyAsync(Lang.Get("lang.kitopia.sign_out"),
                Lang.Get("lang.kitopia.not_signed_in_to_kitopia"), NotificationSeverity.Info);
    }

    private async Task<bool> LoginWithTokenInternalAsync(string? token, PendingOAuthState? exchange,
        CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken);
        try
        {
            // Read saved credentials under the same gate as logout, never before waiting for it.
            var restoring = token is null;
            if (restoring && IsLoggedIn) return true;
            token ??= _config.Config?.userToken?.Trim();
            if (string.IsNullOrWhiteSpace(token) || exchange is not null && !ReferenceEquals(Volatile.Read(ref _pending), exchange))
                return false;

            var result = await FetchUserInfoAsync(token, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (exchange is not null && !ReferenceEquals(Volatile.Read(ref _pending), exchange)) return false;
            var user = result.User;
            if (user is null)
            {
                if (restoring && result.IsNetworkError)
                {
                    user = new UserInfo { UserName = "离线用户", Nickname = "离线账户" };
                    if (File.Exists(KitopiaPaths.UserAvatarPath)) user.AvatarLocalPath = KitopiaPaths.UserAvatarPath;
                }
                else
                {
                    if (result.IsUnauthorized && (restoring || token == CurrentToken)) ClearLocalSession(expired: true);
                    else if (!restoring)
                        _ = _notifications?.NotifyAsync(Lang.Get("lang.kitopia.sign_in_failed"),
                            Lang.Get(result.IsNetworkError ? "lang.kitopia.no_network_connection" : "lang.kitopia.sign_in_to_your_kitopia_account"),
                            NotificationSeverity.Error);
                    return false;
                }
            }

            // Cancellation, a replacement authorization or logout wins until the commit point.
            if (exchange is not null)
            {
                if (!ReferenceEquals(Interlocked.CompareExchange(ref _pending, null, exchange), exchange)) return false;
                NotifyBrowserLoginFinished();
            }
            if (!restoring && !PersistToken(token)) return false;
            CurrentToken = token;
            CurrentUser = user;
            if (result.User is not null) await CacheAvatarAsync(user, token, cancellationToken);
            NotifyUserStateChanged();
            if (!restoring)
                _ = _notifications?.NotifyAsync(Lang.Get("lang.kitopia.signed_in_successfully"),
                    Lang.Format("lang.kitopia.messages.welcome_back_value", user.DisplayName), NotificationSeverity.Success);
            return true;
        }
        finally { _lock.Release(); }
    }

    public async Task LogoutAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CancelBrowserLogin();
        await _lock.WaitAsync(cancellationToken);
        try
        {
            var token = CurrentToken ?? _config.Config?.userToken?.Trim();
            ClearLocalSession(expired: false);
            if (string.IsNullOrWhiteSpace(token)) return;
            try
            {
                using var content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["token"] = token,
                    ["client_id"] = "kitopia-desktop"
                });
                using var response = await _httpClient.PostAsync($"{_config.ApiUrl}/api/v1/oauth/revoke", content, cancellationToken);
                if (!response.IsSuccessStatusCode) Logger.Warning("撤销令牌失败: {StatusCode}", response.StatusCode);
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                Logger.Warning(ex, "向服务器通知撤销令牌时出现异常");
            }
        }
        finally { _lock.Release(); }
    }

    public async Task<bool> RefreshUserInfoAsync(CancellationToken cancellationToken = default)
    {
        await _lock.WaitAsync(cancellationToken);
        try
        {
            if (string.IsNullOrWhiteSpace(CurrentToken)) return false;
            var result = await FetchUserInfoAsync(CurrentToken, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (result.User is null)
            {
                if (result.IsUnauthorized) ClearLocalSession(expired: true);
                return false;
            }
            await CacheAvatarAsync(result.User, CurrentToken, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            CurrentUser = result.User;
            NotifyUserStateChanged();
            return true;
        }
        finally { _lock.Release(); }
    }

    public void OpenWebAccount() => _shell?.Open($"{_config.WebUrl}/account");

    public void CancelBrowserLogin()
    {
        if (Interlocked.Exchange(ref _pending, null) is not null) NotifyBrowserLoginFinished();
    }

    public void OpenBrowserLogin()
    {
        var verifier = Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var state = Base64UrlEncode(RandomNumberGenerator.GetBytes(16));
        var pending = new PendingOAuthState(state, verifier, DateTimeOffset.UtcNow);
        Interlocked.Exchange(ref _pending, pending);
        var redirect = Uri.EscapeDataString("kitopiaurl://action=Login");
        var url = $"{_config.WebUrl}/oauth/authorize?response_type=code&client_id=kitopia-desktop&redirect_uri={redirect}&code_challenge={challenge}&code_challenge_method=S256&state={state}&scope=profile%20plugin:download_self%20scenario:write";
        try
        {
            if (_shell is null) throw new InvalidOperationException("Desktop shell unavailable.");
            _shell.Open(url);
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "打开默认浏览器失败");
            _ = _notifications?.NotifyAsync(Lang.Get("lang.kitopia.unable_to_open_browser"),
                Lang.Format("lang.kitopia.messages.open_this_url_value", url), NotificationSeverity.Warning);
        }
    }

    public async Task<bool> ExchangeCodeAndLoginAsync(string code, string? state = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var pending = Volatile.Read(ref _pending);
        if (pending is null || string.IsNullOrEmpty(pending.State) || pending.State != state?.Trim().TrimEnd('/')) return false;
        // Consume state once but keep an identity that CancelBrowserLogin can invalidate during HTTP.
        var exchange = pending with { State = string.Empty };
        if (!ReferenceEquals(Interlocked.CompareExchange(ref _pending, exchange, pending), pending)) return false;
        try
        {
            if (string.IsNullOrWhiteSpace(code) || DateTimeOffset.UtcNow - pending.CreatedAt > TimeSpan.FromMinutes(5))
                return false;
            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["client_id"] = "kitopia-desktop",
                ["code"] = code.Trim().TrimEnd('/'),
                ["redirect_uri"] = "kitopiaurl://action=Login",
                ["code_verifier"] = pending.CodeVerifier
            });
            using var response = await _httpClient.PostAsync($"{_config.ApiUrl}/api/v1/oauth/token", content, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                Logger.Warning("OAuth 交换令牌失败: {StatusCode}", response.StatusCode);
                return false;
            }
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            if (!doc.RootElement.TryGetProperty("access_token", out var property) || property.GetString() is not { } token ||
                string.IsNullOrWhiteSpace(token)) return false;
            return await LoginWithTokenInternalAsync(token, exchange, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            Logger.Error(ex, "OAuth 交换令牌过程中发生异常");
            return false;
        }
        finally
        {
            var active = Interlocked.CompareExchange(ref _pending, null, exchange);
            if (ReferenceEquals(active, exchange)) NotifyBrowserLoginFinished();
        }
    }

    private static string Base64UrlEncode(byte[] input) =>
        Convert.ToBase64String(input).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private sealed record UserFetchResult(UserInfo? User, bool IsUnauthorized, bool IsNetworkError);

    private async Task<UserFetchResult> FetchUserInfoAsync(string token, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{_config.ApiUrl}/api/v1/user");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
                return new(null, response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden,
                    (int)response.StatusCode >= 500 || response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests);

            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            var root = doc.RootElement;
            if (!root.TryGetProperty("flag", out var flag) || flag.ValueKind != JsonValueKind.True)
                return new(null, flag.ValueKind == JsonValueKind.False, false);
            if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object ||
                !data.TryGetProperty("userName", out var name) || string.IsNullOrWhiteSpace(name.GetString()))
                return new(null, false, false);

            var user = new UserInfo
            {
                UserName = name.GetString()!,
                Nickname = data.TryGetProperty("nickname", out var n) ? n.GetString() ?? string.Empty : string.Empty,
                UserMobile = data.TryGetProperty("userMobile", out var m) ? m.GetString() : null,
                UserEmail = data.TryGetProperty("userEmail", out var e) ? e.GetString() : null,
                State = data.TryGetProperty("state", out var s) && s.TryGetInt32(out var stateVal) ? stateVal : 0,
                CreateTime = data.TryGetProperty("createTime", out var c) && c.TryGetDateTime(out var dt) ? dt : null
            };
            if (data.TryGetProperty("roles", out var roles) && roles.ValueKind == JsonValueKind.Array)
                foreach (var item in roles.EnumerateArray())
                    if (item.GetString() is { } role) user.Roles.Add(role);
            return new(user, false, false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            Logger.Warning(ex, "从服务器拉取用户信息时发生网络异常");
            return new(null, false, true);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            Logger.Warning(ex, "用户信息响应无效");
            return new(null, false, false);
        }
    }

    private async Task CacheAvatarAsync(UserInfo user, string token, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{_config.ApiUrl}/api/v1/user/avatar");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            var bytes = response.IsSuccessStatusCode
                ? await response.Content.ReadAsByteArrayAsync(cancellationToken)
                : await PluginNetworkService.GetAuthorAvatarBytesAsync(user.UserName, cancellationToken);
            if (bytes is not { Length: > 0 }) return;
            user.AvatarBytes = bytes;
            await File.WriteAllBytesAsync(KitopiaPaths.UserAvatarPath, bytes, cancellationToken);
            user.AvatarLocalPath = KitopiaPaths.UserAvatarPath;
        }
        catch (Exception ex) { Logger.Warning(ex, "缓存用户头像失败"); }
    }
}
