using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using PluginCore.CustomScenario.Attribute.Scenario;
using PluginCore.Localization;

namespace KitopiaEx.CustomScenarioMethods;

[ScenarioMethodCategory("lang.kitopiaex.web.category")]
public sealed class WebNodes(HttpClient? httpClient = null)
{
    private const int TextLimit = 4 * 1024 * 1024;
    private const int DownloadLimit = 256 * 1024 * 1024;
    private static readonly HttpClient SharedClient = new(new SocketsHttpHandler
    {
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    });

    private Task<HttpResponseMessage> GetAsync(string url, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
            uri.Host.Length == 0 || uri.UserInfo.Length != 0)
            throw new ArgumentException(Lang.Get("lang.kitopiaex.web.invalid_url"), nameof(url));
        return (httpClient ?? SharedClient).GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    [ScenarioMethod("lang.kitopiaex.web.read", "url=lang.kitopiaex.web.url", "ct=lang.kitopiaex.utility.cancellation",
        "return=lang.kitopiaex.text", Id = "web.read-text")]
    public async Task<string> ReadText([SelfInput] string url = "", CancellationToken ct = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var response = await GetAsync(url, timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        try
        {
            await response.Content.LoadIntoBufferAsync(TextLimit, timeout.Token).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.ConfigurationLimitExceeded)
        {
            throw new InvalidDataException(Lang.Get("lang.kitopiaex.web.text_too_large"), ex);
        }
        timeout.Token.ThrowIfCancellationRequested();
        return await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
    }

    [ScenarioMethod("lang.kitopiaex.web.download", "url=lang.kitopiaex.web.url", "destination=lang.kitopiaex.utility.destination",
        "ct=lang.kitopiaex.utility.cancellation", "return=lang.kitopiaex.saved_path", Id = "web.download-new")]
    public async Task<string> Download([SelfInput] string url = "", [SelfInput] string destination = "", CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        var path = Path.GetFullPath(destination);
        if (Path.Exists(path)) throw new IOException(Lang.Get("lang.kitopiaex.web.exists"));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        var token = timeout.Token;
        using var response = await GetAsync(url, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var expected = response.Content.Headers.ContentLength;
        if (expected > DownloadLimit) throw new InvalidDataException(Lang.Get("lang.kitopiaex.web.file_too_large"));

        var temporary = Path.Combine(Path.GetDirectoryName(path)!, Path.GetRandomFileName());
        var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, true);
        try
        {
            await using (output)
            {
                await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                var buffer = new byte[64 * 1024];
                int count;
                while ((count = await input.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
                {
                    if (output.Position + count > DownloadLimit)
                        throw new InvalidDataException(Lang.Get("lang.kitopiaex.web.file_too_large"));
                    await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                }
                if (expected.HasValue && output.Position != expected.Value)
                    throw new InvalidDataException(Lang.Get("lang.kitopiaex.web.incomplete"));
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: false);
            return path;
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }
    }
}
