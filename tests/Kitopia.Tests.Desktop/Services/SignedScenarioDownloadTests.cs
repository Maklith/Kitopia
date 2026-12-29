using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Kitopia.Desktop.Features.CustomScenario.Services;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Feature.Downloads;
using PluginCore.Config;

namespace KitopiaTest.Services;

[TestClass]
[DoNotParallelize]
public sealed class SignedScenarioDownloadTests
{
    [TestMethod]
    [DataRow(null)]
    [DataRow("1.2.3+build.4")]
    public async Task DownloadScenarioAsync_VerifiedPrivateScenario_ChecksSourceBeforeLocalRewrite(string? version)
    {
        var account = new AccountServiceTests.FakeAccountService { CurrentToken = "scenario-test" };
        using var fixture = new DownloadFixture(account);
        var source = Guid.NewGuid().ToString();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { Uuid = source, Name = "Demo", Nodes = new int[0], Connections = new int[0] });
        var manifest = CreateManifest(source, bytes) with { Publication = "private" };
        using var handler = new ScenarioHandler(fixture, manifest, bytes);
        using var client = new HttpClient(handler);
        var previous = ConfigManger.Configs;
        try
        {
            ConfigManger.Configs = new Dictionary<string, ConfigBase>
            {
                ["KitopiaConfig"] = new KitopiaConfig { userToken = "stale-persisted-token" }
            };
            var root = await ScenarioMarketService.DownloadScenarioAsync(42, version, client, fixture.Manager, CancellationToken.None);
            Assert.AreEqual(version is null ? "/api/v1/scenario/42/manifest" : "/api/v1/scenario/42/manifest?version=1.2.3%2Bbuild.4",
                handler.ManifestPath);
            Assert.AreEqual("Bearer scenario-test", handler.Authorization);
            Assert.AreEqual(1, handler.ContentRequests);
            Assert.AreEqual(source, root["Uuid"]!.GetValue<string>());
            var local = ScenarioMarketService.PrepareImport(root);
            Assert.AreNotEqual(source, local);
            Assert.AreEqual(local, root["Uuid"]!.GetValue<string>());
            Assert.IsTrue(root["ExecutionManual"]!.GetValue<bool>());
            await account.LogoutAsync();
            await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => ScenarioMarketService.DownloadScenarioAsync(
                42, version, client, fixture.Manager, CancellationToken.None));
            Assert.IsNull(handler.Authorization);
            Assert.AreEqual(1, handler.ContentRequests);
        }
        finally
        {
            ConfigManger.Configs = previous;
        }
    }

    [TestMethod]
    [DataRow("id", 0)]
    [DataRow("version", 0)]
    [DataRow("empty", 0)]
    [DataRow("uuid", 1)]
    [DataRow("missing-uuid", 1)]
    public async Task DownloadScenarioAsync_SignedIdentityMismatch_PreventsImport(string error, int expectedRequests)
    {
        using var fixture = new DownloadFixture();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { Uuid = error == "missing-uuid" ? null : Guid.NewGuid().ToString() });
        var manifest = CreateManifest(Guid.NewGuid().ToString(), bytes);
        using var handler = new ScenarioHandler(fixture, manifest, bytes)
        {
            ManifestStatus = error == "empty" ? HttpStatusCode.NoContent : HttpStatusCode.OK
        };
        using var client = new HttpClient(handler);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => ScenarioMarketService.ImportAsync(
            error == "id" ? 43 : 42, version: error == "version" ? "1.2.3+build.5" : manifest.Version,
            manager: fixture.Manager, httpClient: client));
        Assert.AreEqual(expectedRequests, handler.ContentRequests);
    }

    [TestMethod]
    public async Task DownloadScenarioAsync_SignedSizeOverTwoMiB_RejectsBeforeContent()
    {
        using var fixture = new DownloadFixture();
        var bytes = new byte[2 * 1024 * 1024 + 1];
        var manifest = CreateManifest(Guid.NewGuid().ToString(), bytes);
        using var handler = new ScenarioHandler(fixture, manifest, bytes);
        using var client = new HttpClient(handler);
        await Assert.ThrowsAsync<CryptographicException>(() => ScenarioMarketService.DownloadScenarioAsync(
            42, manifest.Version, client, fixture.Manager, CancellationToken.None));
        Assert.AreEqual(0, handler.ContentRequests);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.Unauthorized, false)]
    [DataRow(HttpStatusCode.Forbidden, false)]
    [DataRow(HttpStatusCode.NotFound, false)]
    [DataRow(HttpStatusCode.Forbidden, true)]
    public async Task DownloadScenarioAsync_AccessFailure_PreservesImportError(HttpStatusCode status, bool onContent)
    {
        using var fixture = new DownloadFixture();
        var manifest = CreateManifest(Guid.NewGuid().ToString(), [1]);
        using var handler = new ScenarioHandler(fixture, manifest, [1])
        {
            ManifestStatus = onContent ? HttpStatusCode.OK : status,
            ContentStatus = onContent ? status : HttpStatusCode.OK
        };
        using var client = new HttpClient(handler);
        var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => ScenarioMarketService.DownloadScenarioAsync(
            42, null, client, fixture.Manager, CancellationToken.None));
        StringAssert.Contains(error.Message, "情景不存在或无权访问");
        Assert.AreEqual(status, ((HttpRequestException)error.InnerException!).StatusCode);
        Assert.AreEqual(onContent ? 1 : 0, handler.ContentRequests);
    }

    private static ArtifactManifest CreateManifest(string source, byte[] bytes) => new(Guid.NewGuid(), "scenario",
        "1.2.3+build.4", 1, "any", "scenario.json", bytes.LongLength, Convert.ToHexStringLower(SHA256.HashData(bytes)),
        DateTimeOffset.UtcNow) { ScenarioId = 42, AuthorId = 9, SourceUuid = source };

    private sealed class ScenarioHandler(DownloadFixture fixture, ArtifactManifest manifest, byte[] bytes) : HttpMessageHandler
    {
        public HttpStatusCode ManifestStatus { get; init; } = HttpStatusCode.OK;
        public HttpStatusCode ContentStatus { get; init; } = HttpStatusCode.OK;
        public string? ManifestPath { get; private set; }
        public string? Authorization { get; private set; }
        public int ContentRequests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.AreEqual(HttpMethod.Get, request.Method);
            var uri = request.RequestUri!;
            HttpResponseMessage response;
            if (uri.AbsolutePath == "/api/v1/download/trust") response = fixture.TrustResponse();
            else if (uri.AbsolutePath is "/api/v1/scenario/42/manifest" or "/api/v1/scenario/43/manifest")
            {
                ManifestPath = uri.PathAndQuery;
                Authorization = request.Headers.Authorization?.ToString();
                response = ManifestStatus == HttpStatusCode.OK
                    ? fixture.ManifestResponse(manifest) : new HttpResponseMessage(ManifestStatus);
            }
            else
            {
                Assert.AreEqual($"/api/v1/download/content/{manifest.ArtifactId}", uri.PathAndQuery);
                if (manifest.Publication == "private")
                    Assert.AreEqual(Authorization, request.Headers.Authorization?.ToString());
                ContentRequests++;
                response = new HttpResponseMessage(ContentStatus) { Content = new ByteArrayContent(bytes) };
                response.Headers.ETag = new($"\"sha256-{manifest.Sha256}\"");
            }
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }
}
