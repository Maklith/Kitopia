using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using NuGet.Versioning;
using Kitopia.Feature.Downloads;

public sealed class DeploymentVerifier(HttpClient client, ArtifactProtocol protocol)
{
    private static readonly JsonSerializerOptions EnvelopeJson = new(ArtifactProtocol.Json)
    {
        PropertyNameCaseInsensitive = true
    };

    public async Task VerifyAsync(string apiBaseUrl, string legacyBaseUrl, CancellationToken token)
    {
        var api = HttpsOrigin(apiBaseUrl);
        var legacy = HttpsOrigin(legacyBaseUrl);
        var policy = protocol.VerifyPolicy(await EnvelopeAsync(new Uri(api, "/api/v1/download/trust"), token));
        Console.WriteLine($"Policy {policy.Version}, expires {policy.ExpiresAt:O}, minimum sequence {policy.MinimumClientSequence}");

        var head = protocol.VerifyTree(await EnvelopeAsync(new Uri(api, "/api/v1/download/log/head"), token), policy);
        if (head.Size < 2 || head.IssuedAt < DateTimeOffset.UtcNow.AddMinutes(-15))
            throw new InvalidDataException("Empty, incomplete or stale publication log.");
        Console.WriteLine($"Publication log {head.Size} SHA256 {head.RootHash}");
        var x64 = await LatestAsync(api, "win-x64", policy, head, token);
        var arm64 = await LatestAsync(api, "win-arm64", policy, head, token);
        if (x64.Version != arm64.Version || x64.ArtifactId == arm64.ArtifactId)
            throw new InvalidDataException("Stable installers must have the same version and distinct artifact IDs.");

        var assets = await LegacyAssetsAsync(legacy, x64, arm64, token);
        foreach (var manifest in new[] { x64, arm64 })
        {
            await CheckFileAsync(new Uri(api, $"/api/v1/download/content/{manifest.ArtifactId:D}"), manifest, true, token);
            await CheckFileAsync(new Uri(api, $"/api/v1/download/client/installer/{manifest.RuntimeIdentifier}"), manifest, true, token);
        }
        // The legacy controller only declares GET for downloads.
        foreach (var (url, manifest) in assets)
            await CheckFileAsync(url, manifest, false, token);
        if (policy.ExpiresAt <= DateTimeOffset.UtcNow)
            throw new InvalidDataException("Trust policy expired during verification.");
    }

    private static Uri HttpsOrigin(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.UserInfo.Length != 0 || uri.PathAndQuery != "/" || uri.Fragment.Length != 0 || !uri.IsWellFormedOriginalString())
            throw new ArgumentException("Each base URL must be an HTTPS origin without credentials, path, query or fragment.");
        return uri;
    }

    private async Task<JsonDocument> ReadJsonAsync(Uri url, int limit, CancellationToken token)
    {
        Console.WriteLine($"GET   {url}");
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.StatusCode != HttpStatusCode.OK)
            throw new HttpRequestException($"Expected HTTP 200, got {(int)response.StatusCode} at {url}.");
        await response.Content.LoadIntoBufferAsync(limit, token);
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        return await JsonDocument.ParseAsync(stream, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 12 }, token);
    }

    private async Task<SignedEnvelope> EnvelopeAsync(Uri url, CancellationToken token)
    {
        using var response = await ReadJsonAsync(url, 512 * 1024, token);
        var root = response.RootElement;
        if (!root.GetProperty("flag").GetBoolean()) throw new InvalidDataException($"API returned flag=false at {url}.");
        return root.GetProperty("data").Deserialize<SignedEnvelope>(EnvelopeJson) ?? throw new JsonException("Empty signed envelope.");
    }

    private async Task<ArtifactManifest> LatestAsync(Uri api, string rid, TrustPolicy policy, ArtifactProtocol.TreeHead head, CancellationToken token)
    {
        var url = new Uri(api, $"/api/v1/download/client/latest?rid={rid}&allowPrerelease=false");
        var envelope = await EnvelopeAsync(url, token);
        var manifest = protocol.Verify(envelope, "client", policy);
        var version = manifest.Version;
        if (manifest.RuntimeIdentifier != rid || manifest.Channel != "stable" || manifest.PublishedAt == default ||
            version.Length > 128 || !version.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '+') ||
            !NuGetVersion.TryParse(version, out var parsed) || parsed.IsPrerelease ||
            manifest.FileName != $"Kitopia{version}_{rid}_Installer.exe")
            throw new InvalidDataException($"Expected a stable {rid} Kitopia installer with a matching version and file name.");
        var proofUrl = new Uri(api, $"/api/v1/download/log/inclusion/{manifest.ArtifactId:D}?size={head.Size}");
        using var proof = await ReadJsonAsync(proofUrl, 8192, token);
        var data = proof.RootElement;
        var index = data.GetProperty("index").GetInt32();
        var last = head.Size - 1;
        if (data.GetProperty("size").GetInt32() != head.Size || index < 0 || index > last)
            throw new InvalidDataException("Invalid publication log index.");
        var digest = SHA256.HashData([0, .. envelope.Payload]);
        foreach (var node in data.GetProperty("hashes").EnumerateArray())
        {
            if (last == 0 || node.GetString() is not { Length: 64 } hex || !hex.All(Uri.IsHexDigit))
                throw new InvalidDataException("Malformed publication log proof.");
            var sibling = Convert.FromHexString(hex);
            if ((index & 1) == 1 || index == last)
            {
                digest = SHA256.HashData([1, .. sibling, .. digest]);
                while (index != 0 && (index & 1) == 0) { index >>= 1; last >>= 1; }
            }
            else digest = SHA256.HashData([1, .. digest, .. sibling]);
            index >>= 1;
            last >>= 1;
        }
        if (last != 0 || !digest.AsSpan().SequenceEqual(Convert.FromHexString(head.RootHash)))
            throw new InvalidDataException($"Publication log proof failed for {rid}.");
        Console.WriteLine($"{rid} {version}, sequence {manifest.Sequence}, {manifest.ArtifactId:D}, {manifest.FileSize} bytes, SHA256 {manifest.Sha256}");
        return manifest;
    }

    private async Task<Dictionary<Uri, ArtifactManifest>> LegacyAssetsAsync(Uri legacy, ArtifactManifest x64,
        ArtifactManifest arm64, CancellationToken token)
    {
        using var list = await ReadJsonAsync(new Uri(legacy, "/repos/Maklith/kitopia/releases"), 2 * 1024 * 1024, token);
        var stable = list.RootElement.EnumerateArray().FirstOrDefault(release =>
            !release.GetProperty("draft").GetBoolean() && !release.GetProperty("prerelease").GetBoolean());
        if (stable.ValueKind != JsonValueKind.Object || stable.GetProperty("tag_name").GetString() != x64.Version)
            throw new InvalidDataException($"Expected the first legacy stable release to be {x64.Version}.");

        var expected = new Dictionary<string, ArtifactManifest>
        {
            [x64.FileName] = x64,
            [arm64.FileName] = arm64,
            [$"Kitopia{x64.Version}_Installer.exe"] = x64
        };
        var assets = new Dictionary<Uri, ArtifactManifest>();
        foreach (var asset in stable.GetProperty("assets").EnumerateArray())
        {
            var name = asset.GetProperty("name").GetString();
            if (name is null || !expected.Remove(name, out var manifest) || asset.GetProperty("size").GetInt64() != manifest.FileSize)
                throw new InvalidDataException("Unexpected, duplicate or incorrectly sized legacy asset.");
            var path = $"/Maklith/Kitopia/releases/download/{Uri.EscapeDataString(x64.Version)}/{Uri.EscapeDataString(name)}";
            var target = new Uri(legacy, path);
            // Even a local API may advertise the production URL. Never request a server-supplied URL.
            var advertised = asset.GetProperty("browser_download_url").GetString();
            if (advertised != "https://update.kitopia.top" + path && advertised != target.AbsoluteUri)
                throw new InvalidDataException($"Invalid legacy download URL for {name}.");
            assets.Add(target, manifest);
        }
        if (expected.Count > 0) throw new InvalidDataException($"Missing legacy assets: {string.Join(", ", expected.Keys)}.");
        return assets;
    }

    private async Task CheckFileAsync(Uri url, ArtifactManifest manifest, bool checkHead, CancellationToken token)
    {
        Console.WriteLine($"Check {url}");
        var size = manifest.FileSize;
        var etag = new EntityTagHeaderValue($"\"sha256-{manifest.Sha256.ToLowerInvariant()}\"");
        var prefix = new byte[Math.Min(4096, size)];
        var buffer = new byte[64 * 1024];
        if (checkHead)
        {
            using var request = new HttpRequestMessage(HttpMethod.Head, url);
            using var head = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            CheckHeaders(head, "HEAD", false);
        }
        using (var request = new HttpRequestMessage(HttpMethod.Get, url))
        {
            request.Headers.Range = new RangeHeaderValue(0, prefix.Length - 1);
            request.Headers.IfRange = new RangeConditionHeaderValue(etag);
            using var range = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            CheckHeaders(range, "Range", true);
            await using var stream = await range.Content.ReadAsStreamAsync(token);
            await stream.ReadExactlyAsync(prefix, token);
            if (await stream.ReadAsync(buffer.AsMemory(0, 1), token) != 0) throw new InvalidDataException($"Excess range data at {url}.");
        }
        using var full = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
        CheckHeaders(full, "GET", false);
        await using var content = await full.Content.ReadAsStreamAsync(token);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await content.ReadExactlyAsync(buffer.AsMemory(0, prefix.Length), token);
        if (!prefix.AsSpan().SequenceEqual(buffer.AsSpan(0, prefix.Length)))
            throw new InvalidDataException($"Range does not match complete response at {url}.");
        hash.AppendData(prefix);
        long length = prefix.Length;
        int read;
        while ((read = await content.ReadAsync(buffer, token)) > 0)
        {
            length += read;
            if (length > size) throw new InvalidDataException($"Excess data at {url}.");
            hash.AppendData(buffer, 0, read);
        }
        if (length != size || !hash.GetHashAndReset().AsSpan().SequenceEqual(Convert.FromHexString(manifest.Sha256)))
            throw new InvalidDataException($"Length or SHA256 mismatch at {url}.");
        Console.WriteLine($"OK    {url} ({size} bytes, SHA256 verified)");

        void CheckHeaders(HttpResponseMessage response, string operation, bool partial)
        {
            var status = partial ? HttpStatusCode.PartialContent : HttpStatusCode.OK;
            var headers = response.Content.Headers;
            if (response.StatusCode != status)
                throw new HttpRequestException($"{operation} expected HTTP {(int)status}, got {(int)response.StatusCode} at {url}.");
            if (!etag.Equals(response.Headers.ETag) || headers.ContentLength != (partial ? prefix.Length : size) ||
                headers.ContentEncoding.Count != 0 || !response.Headers.AcceptRanges.Contains("bytes") ||
                !Equals(headers.ContentRange, partial ? new ContentRangeHeaderValue(0, prefix.Length - 1, size) : null))
                throw new InvalidDataException($"{operation} invalid ETag, length, encoding or range headers at {url}.");
        }
    }
}
