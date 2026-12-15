#pragma warning disable SYSLIB5006
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Kitopia.Feature.Downloads;

var now = DateTimeOffset.UtcNow;
using var rootKey = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa87);
var ca = new CertificateRequest("CN=Offline Test Root", rootKey);
ca.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
ca.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
using var root = ca.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(1));
using var key = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa65);
var leaf = new CertificateRequest("CN=Offline Test Client", key);
leaf.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
leaf.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
leaf.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new(ArtifactProtocol.Purpose("client")) }, true));
using var certificate = leaf.Create(root.SubjectName, X509SignatureGenerator.CreateForMLDsa(rootKey),
    now.AddMinutes(-1), now.AddHours(1), [1]);
using var protocol = new ArtifactProtocol(root.RawData);

var policy = new TrustPolicy(1, now.AddMinutes(-1), now.AddHours(1), [], [], 5);
var x64Bytes = RandomNumberGenerator.GetBytes(150_000);
var armBytes = RandomNumberGenerator.GetBytes(160_000);
ArtifactManifest Manifest(string rid, byte[] bytes) => new(Guid.NewGuid(), "client", "1.2.3", 1, rid,
    $"Kitopia1.2.3_{rid}_Installer.exe", bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)), now)
    { Product = "kitopia", Channel = "stable", PackageType = "installer", Sequence = 5 };
var x64 = Manifest("win-x64", x64Bytes);
var arm = Manifest("win-arm64", armBytes);
var trust = ArtifactProtocol.SignPolicy(policy, root.RawData, rootKey);
var signedX64 = ArtifactProtocol.SignArtifact(x64, certificate.RawData, key);
var signedArm = ArtifactProtocol.SignArtifact(arm, certificate.RawData, key);
using var logKey = MLDsa.GenerateKey(System.Security.Cryptography.MLDsaAlgorithm.MLDsa65);
var logRequest = new CertificateRequest("CN=Offline Test Log", logKey);
logRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
logRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
logRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new(ArtifactProtocol.Purpose("log")) }, true));
using var logCert = logRequest.Create(root.SubjectName, X509SignatureGenerator.CreateForMLDsa(rootKey),
    now.AddMinutes(-1), now.AddHours(1), [2]);
var left = SHA256.HashData([0, .. signedX64.Payload]);
var right = SHA256.HashData([0, .. signedArm.Payload]);
var treeHash = Convert.ToHexStringLower(SHA256.HashData([1, .. left, .. right]));
SignedEnvelope Tree(DateTimeOffset timestamp, bool wrongPurpose = false)
{
    var payload = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new ArtifactProtocol.TreeHead(2, treeHash, timestamp), ArtifactProtocol.Json);
    var cert = wrongPurpose ? certificate.RawData : logCert.RawData;
    byte[] message = [.. "Kitopia.Tree.v1\n"u8, .. payload];
    var signature = (wrongPurpose ? key : logKey).SignData(message);
    return new("kitopia-tree-v1", "ML-DSA-65", ArtifactProtocol.Fingerprint(cert), payload, signature, cert);
}
var signedTree = Tree(now);
const string alias = "Kitopia1.2.3_Installer.exe";
const string api = "https://localhost:5111";
const string legacy = "https://localhost:5112";
const string download = "/Maklith/Kitopia/releases/download/1.2.3/";

foreach (var test in new[] { "valid", "http", "redirect", "no release", "bad policy", "revoked", "bad signature",
             "wrong rid", "version skew", "prerelease", "legacy host", "missing alias", "head", "range headers",
             "range bytes", "etag", "http error", "truncated", "corrupt installer", "corrupt alias",
             "log signature", "log purpose", "log revoked", "stale head", "bad proof", "bad index", "bad size" })
{
    var requests = new HashSet<string>();
    using var http = new HttpClient(new FakeServer(Respond));
    try
    {
        await new DeploymentVerifier(http, protocol).VerifyAsync(test == "http" ? "http://localhost" : api, legacy, default);
        if (test != "valid" || requests.Count != 7 + 4 * 3 + 3 * 2)
            throw new InvalidOperationException($"Unexpected acceptance or request count for {test}.");
    }
    catch (Exception error) when (test != "valid" && error is ArgumentException or InvalidDataException or
                                CryptographicException or HttpRequestException)
    {
        Console.WriteLine($"Rejected {test}: {error.Message}");
    }

    HttpResponseMessage Respond(HttpRequestMessage request)
    {
        var uri = request.RequestUri!;
        var path = uri.PathAndQuery;
        var range = request.Headers.Range is not null;
        var head = request.Method == HttpMethod.Head;
        var origin = path.StartsWith("/api/") ? api : legacy;
        if (uri.GetLeftPart(UriPartial.Authority) != origin || (!head && request.Method != HttpMethod.Get) ||
            !requests.Add($"{request.Method} {range} {path}")) throw new InvalidOperationException($"Unexpected request {request}.");
        if (path.StartsWith("/api/v1/download/log/inclusion/", StringComparison.Ordinal))
        {
            var x = path == $"/api/v1/download/log/inclusion/{x64.ArtifactId:D}?size=2";
            if (!x && path != $"/api/v1/download/log/inclusion/{arm.ArtifactId:D}?size=2") throw new InvalidOperationException();
            return new() { Content = JsonContent.Create(new { index = test == "bad index" ? 2 : x ? 0 : 1,
                size = test == "bad size" ? 3 : 2, hashes = new[] { Convert.ToHexString(test == "bad proof" ? new byte[32] : x ? right : left) } }) };
        }
        switch (path)
        {
            case "/api/v1/download/log/head":
                return Envelope(test switch
                {
                    "log signature" => signedTree with { Signature = new byte[signedTree.Signature.Length] },
                    "log purpose" => Tree(now, true),
                    "stale head" => Tree(now.AddHours(-1)),
                    _ => signedTree
                });
            case "/api/v1/download/trust":
                if (test == "redirect") return new HttpResponseMessage(HttpStatusCode.Redirect)
                    { Headers = { Location = new Uri("https://unknown.invalid/") } };
                return Envelope(test switch
                {
                    "log revoked" => ArtifactProtocol.SignPolicy(policy with { RevokedCertificates = [signedTree.CertificateId] }, root.RawData, rootKey),
                    "bad policy" => trust with { Signature = new byte[trust.Signature.Length] },
                    "revoked" => ArtifactProtocol.SignPolicy(policy with { RevokedArtifacts = [arm.ArtifactId] }, root.RawData, rootKey),
                    _ => trust
                });
            case "/api/v1/download/client/latest?rid=win-x64&allowPrerelease=false":
                return test == "no release" ? new HttpResponseMessage(HttpStatusCode.NoContent) : Envelope(signedX64);
            case "/api/v1/download/client/latest?rid=win-arm64&allowPrerelease=false":
                return Envelope(test switch
                {
                    "bad signature" => signedArm with { Signature = new byte[signedArm.Signature.Length] },
                    "wrong rid" => signedX64,
                    "version skew" => ArtifactProtocol.SignArtifact(arm with { Version = "1.2.4", FileName = "Kitopia1.2.4_win-arm64_Installer.exe" }, certificate.RawData, key),
                    "prerelease" => ArtifactProtocol.SignArtifact(arm with { Channel = "prerelease" }, certificate.RawData, key),
                    _ => signedArm
                });
            case "/repos/Maklith/kitopia/releases":
                var assets = new[] { x64.FileName, arm.FileName, alias }.Where(n => test != "missing alias" || n != alias)
                    .Select(name => new { name, size = name == arm.FileName ? arm.FileSize : x64.FileSize,
                        browser_download_url = (test == "legacy host" ? "https://unknown.invalid" : "https://update.kitopia.top") + download + name });
                return new HttpResponseMessage { Content = JsonContent.Create(new[] {
                    new { tag_name = "1.3.0-rc", draft = false, prerelease = true, assets },
                    new { tag_name = "1.2.3", draft = false, prerelease = false, assets } }) };
        }
        var item = new[] { x64, arm }.Single(m => path == $"/api/v1/download/content/{m.ArtifactId:D}" ||
            path == $"/api/v1/download/client/installer/{m.RuntimeIdentifier}" || path == download + m.FileName ||
            path == download + alias && m == x64);
        var bytes = item == x64 ? x64Bytes : armBytes;
        var etag = $"\"sha256-{item.Sha256.ToLowerInvariant()}\"";
        if (range && (request.Headers.Range!.ToString() != "bytes=0-4095" || request.Headers.IfRange?.ToString() != etag))
            throw new InvalidOperationException("Unexpected Range/If-Range request.");
        if (!head && !range && test == "http error") return new HttpResponseMessage(HttpStatusCode.BadGateway);
        var body = head ? [] : range ? bytes[..4096] : test == "truncated" ? bytes[..^1] : bytes;
        if (range && test == "range bytes") body[0] ^= 1;
        if (!head && !range && (test == "corrupt installer" && path.Contains("/content/") ||
                                test == "corrupt alias" && path == download + alias))
        {
            body = bytes.ToArray();
            body[^1] ^= 1;
        }
        var result = new HttpResponseMessage(range ? HttpStatusCode.PartialContent : HttpStatusCode.OK)
            { Content = new ByteArrayContent(body) };
        result.Headers.AcceptRanges.Add("bytes");
        result.Headers.ETag = new EntityTagHeaderValue(etag, test == "etag");
        if (head || !range && test == "truncated") result.Content.Headers.ContentLength = test == "head" ? 1 : bytes.Length;
        if (range) result.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, 4095, test == "range headers" ? 9999 : bytes.Length);
        return result;
    }
}
Console.WriteLine("PASS  All offline deployment checks.");

static HttpResponseMessage Envelope(SignedEnvelope data) => new() { Content = JsonContent.Create(new { flag = true, data }) };

sealed class FakeServer(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
        Task.FromResult(respond(request));
}
