using System.Buffers;
using System.Collections.Frozen;
using System.Text.RegularExpressions;
using Kitopia.Desktop.Abstractions.Shell;
using Kitopia.Feature.Localization;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.SearchWindow.InputData;

namespace Kitopia.Desktop.Features.Search.InputProcessing;

public sealed partial class UrlAnalyzer(IServiceProvider? services = null) : IAction
{
    private const string ActionId = "kitopia/search/url";
    private const int Icon = 62555;

    private static readonly FrozenSet<string> CommonWebTlds = FrozenSet.ToFrozenSet(
    [
        "com", "cn", "org", "net", "edu", "gov", "io", "dev", "me", "co",
        "info", "biz", "xyz", "top", "vip", "cc", "tv", "uk", "de", "jp",
        "fr", "ru", "hk", "tw", "us", "ca", "au", "eu", "sg", "kr",
        "site", "online", "tech", "wiki", "club", "shop", "store", "cloud"
    ], StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> CommonWebTldsLookup =
        CommonWebTlds.GetAlternateLookup<ReadOnlySpan<char>>();

    private static readonly SearchValues<char> AuthorityEndChars = SearchValues.Create("/?#");

    public ActionDefinition Definition { get; } = new()
    {
        Id = ActionId,
        Name = "lang.kitopia.search.type.url",
        Description = "lang.kitopia.search.type.url",
        Category = "lang.kitopia.search_and_windows",
        IconSymbol = Icon,
        Order = 4,
        Surfaces = ActionSurface.Search
    };

    public IEnumerable<ActionSuggestion> GetSuggestions(ActionContext context)
    {
        var inputs = BuiltInSearchInputs.GetInputs(context);
        foreach (var input in inputs)
        {
            if (input.InputType != InputType.网址 || input.Data is not string inputUrl)
                continue;

            if (!TryNormalizeHttpUrl(inputUrl, out var url))
                continue;

            var values = BuiltInSearchInputs.Bind(context);
            values["url"] = url;
            yield return new ActionSuggestion(
                Lang.Format("lang.kitopia.messages.open_website_value", url),
                values,
                null,
                Icon,
                false,
                url,
                FileType: FileType.URL);
        }
    }

    public ValueTask ExecuteAsync(ActionContext context, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var rawUrl = context.GetValue<string>("url") ??
                     BuiltInSearchInputs.GetInputs(context)
                         .FirstOrDefault(input => input.InputType == InputType.网址)?.Data as string;
        if (!TryNormalizeHttpUrl(rawUrl, out var url))
            throw new ArgumentException("网址动作缺少有效网址输入。", nameof(context));

        var shell = services?.GetRequiredService<IDesktopShell>()
                    ?? throw new InvalidOperationException("网址动作需要 IDesktopShell 服务。");
        shell.Open(url);
        return ValueTask.CompletedTask;
    }

    internal static bool TryNormalizeHttpUrl(string? value, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var trimmed = value.Trim();
        foreach (var ch in trimmed)
        {
            if (char.IsWhiteSpace(ch))
                return false;
        }

        var trimmedSpan = trimmed.AsSpan();
        var authorityEnd = trimmedSpan.IndexOfAny(AuthorityEndChars);
        var schemeEnd = trimmed.IndexOf("://", StringComparison.Ordinal);

        // Explicit scheme: only treat "://" before the first "/?#" delimiter as a scheme separator.
        if (schemeEnd >= 0 && (authorityEnd < 0 || schemeEnd < authorityEnd))
        {
            if (Uri.TryCreate(trimmed, UriKind.Absolute, out var explicitUri) &&
                IsWebScheme(explicitUri.Scheme) &&
                !string.IsNullOrEmpty(explicitUri.Host))
            {
                normalized = explicitUri.ToString();
                return true;
            }
            return false;
        }

        // Reject rooted local paths and non-web schemes such as javascript: or mailto:.
        if (Path.IsPathRooted(trimmed))
            return false;

        var authority = authorityEnd >= 0 ? trimmedSpan[..authorityEnd] : trimmedSpan;
        var host = authority;
        var portIndex = authority.LastIndexOf(':');
        var hasPort = false;
        if (portIndex >= 0)
        {
            var portSpan = authority[(portIndex + 1)..];
            if (!int.TryParse(portSpan, out var port) || port is <= 0 or > 65535)
                return false;
            host = authority[..portIndex];
            hasPort = true;
        }

        var isLocalhost = host.Equals("localhost", StringComparison.OrdinalIgnoreCase);
        if (isLocalhost)
        {
            // Require a port or path/query so plain word "localhost" does not steal ordinary searches.
            if (!hasPort && authorityEnd < 0)
                return false;
        }
        else if (!IsLikelyWebDomain(host))
        {
            return false;
        }

        var scheme = isLocalhost ? "http://" : "https://";
        if (Uri.TryCreate(scheme + trimmed, UriKind.Absolute, out var uri) &&
            IsWebScheme(uri.Scheme) &&
            !string.IsNullOrEmpty(uri.Host))
        {
            normalized = uri.ToString();
            return true;
        }

        return false;
    }

    private static bool IsLikelyWebDomain(ReadOnlySpan<char> host)
    {
        if (host.Length is < 3 or > 255 || !DomainRegex().IsMatch(host))
            return false;

        if (host.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
            return true;

        var lastDot = host.LastIndexOf('.');
        return lastDot > 0 && CommonWebTldsLookup.Contains(host[(lastDot + 1)..]);
    }

    private static bool IsWebScheme(string scheme) =>
        scheme.Equals("http", StringComparison.OrdinalIgnoreCase) ||
        scheme.Equals("https", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"^(?:[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?\.)+[a-zA-Z]{2,}$")]
    private static partial Regex DomainRegex();
}
