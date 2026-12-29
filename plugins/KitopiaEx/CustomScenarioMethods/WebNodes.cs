using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using PluginCore.CustomScenario.Attribute.Scenario;
using PluginCore.Localization;

namespace KitopiaEx.CustomScenarioMethods;

[ScenarioMethodCategory("lang.kitopiaex.web.category")]
public sealed class WebNodes(HttpClient? httpClient = null)
{
    private const int TextLimit = 4 * 1024 * 1024;
    private const int DownloadLimit = 256 * 1024 * 1024;
    private const int UploadLimit = 16 * 1024 * 1024;
    private static readonly HttpClient SharedClient = new(new SocketsHttpHandler
    {
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    });
    // Preserve redirects for plain reads and downloads, but never forward custom headers or uploads.
    private static readonly HttpClient RequestClient = new(new SocketsHttpHandler
    {
        UseCookies = false, AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    });

    internal static Uri ValidateUrl(string url, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
            uri.Host.Length == 0 || uri.UserInfo.Length != 0)
            throw new ArgumentException(Lang.Get("lang.kitopiaex.web.invalid_url"), nameof(url));
        return uri;
    }

    [ScenarioMethod("lang.kitopiaex.web.read", "url=lang.kitopiaex.web.url", "ct=lang.kitopiaex.utility.cancellation",
        "return=lang.kitopiaex.text", Id = "web.read-text")]
    public async Task<string> ReadText([SelfInput, Required] string url = "", CancellationToken ct = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var response = await (httpClient ?? SharedClient).GetAsync(ValidateUrl(url, ct),
            HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await ReadContent(response, timeout.Token).ConfigureAwait(false);
    }

    [AutoUnbox]
    public sealed record Response([property: AutoUnboxProperty] string Text, [property: AutoUnboxProperty] int StatusCode);

    [ScenarioMethod("lang.kitopiaex.web.request", "url=lang.kitopiaex.web.url", "method=lang.kitopiaex.web.method",
        "headers=lang.kitopiaex.web.headers", "body=lang.kitopiaex.web.body", "contentType=lang.kitopiaex.web.content_type",
        "ct=lang.kitopiaex.utility.cancellation", "Text=lang.kitopiaex.text", "StatusCode=lang.kitopiaex.web.status", Id = "web.request")]
    public Task<Response> Request([SelfInput, Required] string url = "", [SelfInput] string method = "GET",
        [SelfInput] string headers = "{}", [SelfInput] string body = "", [SelfInput] string contentType = "application/json",
        CancellationToken ct = default) => SendText(url, method, headers, body, contentType, null, ct);

    [AutoUnbox]
    public sealed record DetailedResponse([property: AutoUnboxProperty] string Text,
        [property: AutoUnboxProperty] int StatusCode,
        [property: AutoUnboxProperty, PasswordPropertyText(true)] Dictionary<string, object?> Headers);

    [ScenarioMethod("lang.kitopiaex.web.request_headers", "url=lang.kitopiaex.web.url", "method=lang.kitopiaex.web.method",
        "headers=lang.kitopiaex.web.headers", "body=lang.kitopiaex.web.body", "contentType=lang.kitopiaex.web.content_type",
        "ct=lang.kitopiaex.utility.cancellation", "Text=lang.kitopiaex.text", "StatusCode=lang.kitopiaex.web.status",
        "Headers=lang.kitopiaex.web.response_headers", Id = "web.request-with-headers")]
    public static async Task<DetailedResponse> RequestWithHeaders([SelfInput, Required] string url = "", [SelfInput] string method = "GET",
        [SelfInput] string headers = "{}", [SelfInput] string body = "", [SelfInput] string contentType = "application/json",
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var responseHeaders = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        var response = await KitopiaEx.RequiredServices.GetRequiredService<WebNodes>()
            .SendText(url, method, headers, body, contentType, responseHeaders, ct).ConfigureAwait(false);
        return new DetailedResponse(response.Text, response.StatusCode, responseHeaders);
    }

    private async Task<Response> SendText(string url, string method, string headers, string body, string contentType,
        Dictionary<string, object?>? responseHeaders, CancellationToken ct)
    {
        var uri = ValidateUrl(url, ct);
        if (Encoding.UTF8.GetByteCount(body) > TextLimit) throw new InvalidDataException(Lang.Get("lang.kitopiaex.web.body_too_large"));
        var verb = method.Trim().ToUpperInvariant();
        if (verb is not ("GET" or "POST" or "PUT" or "PATCH" or "DELETE")) throw new ArgumentException(nameof(method));
        if (verb == "GET" && body.Length != 0) throw new ArgumentException(nameof(body));
        using var request = new HttpRequestMessage(new HttpMethod(verb), uri);
        if (body.Length != 0 || verb is "POST" or "PUT" or "PATCH")
            request.Content = new StringContent(body, Encoding.UTF8, System.Net.Http.Headers.MediaTypeHeaderValue.Parse(contentType));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        return await Send(request, headers, responseHeaders, timeout.Token).ConfigureAwait(false);
    }

    [ScenarioMethod("lang.kitopiaex.web.upload", "url=lang.kitopiaex.web.url", "path=lang.kitopiaex.utility.source",
        "field=lang.kitopiaex.web.file_field", "headers=lang.kitopiaex.web.headers", "ct=lang.kitopiaex.utility.cancellation",
        "Text=lang.kitopiaex.text", "StatusCode=lang.kitopiaex.web.status", "Headers=lang.kitopiaex.web.response_headers",
        Id = "web.upload-file")]
    public static async Task<DetailedResponse> UploadFile([SelfInput, Required] string url = "", [SelfInput, Required] string path = "",
        [SelfInput] string field = "file", [SelfInput] string headers = "{}", CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, ValidateUrl(url, ct));
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentException.ThrowIfNullOrWhiteSpace(field);
        var name = Path.GetFileName(path);
        if (field.Length > 256 || field.Any(char.IsControl) || field.Contains('"') || name.Any(char.IsControl) || name.Contains('"'))
            throw new ArgumentException(Lang.Get("lang.kitopiaex.web.invalid_part"));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        var form = new MultipartFormDataContent();
        request.Content = form;
        await using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true))
        {
            // Snapshot exactly the checked length, even if another process appends during the read.
            var length = file.Length;
            if (length > UploadLimit) throw new InvalidDataException(Lang.Get("lang.kitopiaex.web.upload_too_large"));
            var bytes = new byte[(int)length];
            await file.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
            var part = new ByteArrayContent(bytes);
            part.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
            form.Add(part, field, name);
        }
        var responseHeaders = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        var response = await KitopiaEx.RequiredServices.GetRequiredService<WebNodes>()
            .Send(request, headers, responseHeaders, token).ConfigureAwait(false);
        return new DetailedResponse(response.Text, response.StatusCode, responseHeaders);
    }

    private async Task<Response> Send(HttpRequestMessage request, string headers, Dictionary<string, object?>? responseHeaders,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Encoding.UTF8.GetByteCount(headers) > 64 * 1024) throw new InvalidDataException(Lang.Get("lang.kitopiaex.web.headers_too_large"));
        using var fields = JsonDocument.Parse(headers);
        foreach (var field in fields.RootElement.EnumerateObject())
        {
            if (field.Name.ToUpperInvariant() is "HOST" or "TRANSFER-ENCODING" or "CONNECTION" or "UPGRADE" ||
                field.Value.ValueKind != JsonValueKind.String) throw new ArgumentException(nameof(headers));
            request.Headers.Add(field.Name, field.Value.GetString());
        }
        using var response = await (httpClient ?? RequestClient).SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
            ct).ConfigureAwait(false);
        if (responseHeaders is not null)
        {
            foreach (var header in response.Headers.NonValidated.Concat(response.Content.Headers.NonValidated))
                responseHeaders[header.Key] = header.Value.Count == 1 ? header.Value.ToString() : header.Value.ToArray();
        }
        return new Response(await ReadContent(response, ct).ConfigureAwait(false), (int)response.StatusCode);
    }

    private static async Task<string> ReadContent(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            await response.Content.LoadIntoBufferAsync(TextLimit, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.ConfigurationLimitExceeded)
        {
            throw new InvalidDataException(Lang.Get("lang.kitopiaex.web.text_too_large"), ex);
        }
        ct.ThrowIfCancellationRequested();
        return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }

    [ScenarioMethod("lang.kitopiaex.web.download", "url=lang.kitopiaex.web.url", "destination=lang.kitopiaex.utility.destination",
        "ct=lang.kitopiaex.utility.cancellation", "return=lang.kitopiaex.saved_path", Id = "web.download-new")]
    public async Task<string> Download([SelfInput, Required] string url = "", [SelfInput, Required] string destination = "", CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        var path = Path.GetFullPath(destination);
        if (Path.Exists(path)) throw new IOException(Lang.Get("lang.kitopiaex.web.exists"));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        var token = timeout.Token;
        using var response = await (httpClient ?? SharedClient).GetAsync(ValidateUrl(url, token),
            HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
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
