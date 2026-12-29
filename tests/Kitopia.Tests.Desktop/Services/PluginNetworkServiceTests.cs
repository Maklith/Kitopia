using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using CpuArchitecture = System.Runtime.InteropServices.Architecture;
using Kitopia.Desktop.Features.Services.Downloads;
using Kitopia.Desktop.Features.Services.Plugin;
using Kitopia.Desktop.Features.Utils;
using Kitopia.Feature.Downloads;

namespace KitopiaTest.Services;

[TestClass]
[DoNotParallelize]
public sealed class PluginNetworkServiceTests
{
    [TestMethod]
    public async Task RequestCache_CanceledWaiter_DoesNotCancelOrReplaceSharedRequest()
    {
        var response = new TaskCompletionSource<OnlinePluginInfo?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        var calls = 0;
        var cache = new PluginNetworkService.RequestCache<OnlinePluginInfo>(2, TimeSpan.FromMinutes(5), _ =>
        {
            calls++;
            return response.Task;
        });
        var canceled = cache.GetAsync("demo", cancellation.Token);
        var remaining = cache.GetAsync(" DEMO ");
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => canceled);
        Assert.IsFalse(remaining.IsCompleted);
        var late = cache.GetAsync("demo");
        var info = new OnlinePluginInfo { NameSign = "demo" };
        response.SetResult(info);
        Assert.AreSame(info, await remaining);
        Assert.AreSame(info, await late);
        Assert.AreSame(info, await cache.GetAsync("demo"));
        Assert.AreEqual(1, calls);
    }

    [TestMethod]
    public async Task RequestCache_CancellationBeforeAvatarCompletion_PublishesAndReleasesPendingEntry()
    {
        var response = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        byte[] first = [1], replacement = [2];
        var calls = 0;
        var cache = new PluginNetworkService.RequestCache<byte[]>(1, TimeSpan.FromDays(1), _ =>
            ++calls == 1 ? response.Task : Task.FromResult<byte[]?>(replacement));
        var waiter = cache.GetAsync("demo", cancellation.Token);
        // Keep the producer task only as a completion barrier; no active wait when the response arrives.
        var producer = cache.GetAsync("demo");
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => waiter);
        response.SetResult(first);
        await producer;
        Assert.AreSame(first, await cache.GetAsync("demo"));
        cache.Publish("other", [3]);
        Assert.AreSame(replacement, await cache.GetAsync("demo"), "Eviction must not expose a stale pending task.");
        Assert.AreEqual(2, calls);
    }

    [TestMethod]
    public async Task RequestCache_SynchronousCompletionAndFailures_AllowRetryWithoutRetainingUncacheableResults()
    {
        var calls = 0;
        byte[] oversized = new byte[512 * 1024 + 1], valid = [1];
        var cache = new PluginNetworkService.RequestCache<byte[]>(1, TimeSpan.FromDays(1), _ => ++calls switch
        {
            1 => throw new InvalidOperationException(),
            2 => Task.FromException<byte[]?>(new IOException()),
            3 => Task.FromResult<byte[]?>(null),
            4 => Task.FromResult<byte[]?>([]),
            5 => Task.FromResult<byte[]?>(oversized),
            _ => Task.FromResult<byte[]?>(valid)
        });
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => cache.GetAsync("demo"));
        await Assert.ThrowsExactlyAsync<IOException>(() => cache.GetAsync("demo"));
        Assert.IsNull(await cache.GetAsync("demo"));
        Assert.AreEqual(0, (await cache.GetAsync("demo"))!.Length);
        Assert.AreSame(oversized, await cache.GetAsync("demo"));
        Assert.AreSame(valid, await cache.GetAsync("demo"));
        Assert.AreSame(valid, await cache.GetAsync("demo"));
        Assert.AreEqual(6, calls);
    }

    [TestMethod]
    public async Task FetchPluginAvatarAsync_PngResponseReturnsOriginalBytesWithAuthorizedRequest()
    {
        var png = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jRZkAAAAASUVORK5CYII=");
        using var handler = new AvatarResponseHandler(HttpStatusCode.OK, png);
        using var client = new HttpClient(handler);
        var account = new AccountServiceTests.FakeAccountService { CurrentToken = "avatar-test-token" };
        var result = await PluginNetworkService.FetchPluginAvatarAsync("kitopiaonnxruntimecuda", client, account);
        CollectionAssert.AreEqual(png, result);
        Assert.AreEqual("/api/v1/plugin/avatar?namesign=kitopiaonnxruntimecuda", handler.RequestUri?.PathAndQuery);
        Assert.AreEqual("Bearer avatar-test-token", handler.Authorization);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.NotFound)]
    [DataRow(HttpStatusCode.Forbidden)]
    [DataRow(HttpStatusCode.InternalServerError)]
    public async Task FetchPluginAvatarAsync_FailedResponseReturnsNoImage(HttpStatusCode statusCode)
    {
        using var client = new HttpClient(new AvatarResponseHandler(statusCode, [0x89, 0x50, 0x4e, 0x47]));

        Assert.IsNull(await PluginNetworkService.FetchPluginAvatarAsync("missing", client));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task DownloadArchiveAsync_StreamingResponse_ReportsReceivedBytes(bool hasContentLength)
    {
        var bytes = Enumerable.Range(0, 16384).Select(index => (byte)index).ToArray();
        using var fixture = new DownloadFixture();
        using var client = new HttpClient(new DownloadResponseHandler(fixture, CreateManifest(bytes), bytes, hasContentLength));
        var archive = KitopiaPaths.GetTempFilePath($"kitopia-download-{Guid.NewGuid():N}.zip");
        var reports = new List<(long Downloaded, long? Total)>();
        try
        {
            await PluginNetworkService.DownloadArchiveAsync("progress_test", "1.0.0", archive, client,
                (downloaded, total) => reports.Add((downloaded, total)), CancellationToken.None, fixture.Manager);

            CollectionAssert.AreEqual(bytes, await File.ReadAllBytesAsync(archive));
            Assert.AreEqual(0L, reports[0].Downloaded);
            Assert.AreEqual((long?)bytes.Length, reports[0].Total);
            Assert.IsTrue(reports.Any(report => report.Downloaded > 0 && report.Downloaded < bytes.Length));
            Assert.AreEqual((bytes.LongLength, (long?)bytes.Length), reports[^1]);
            Assert.IsTrue(reports.Zip(reports.Skip(1)).All(pair => pair.First.Downloaded <= pair.Second.Downloaded));
        }
        finally
        {
            File.Delete(archive);
        }
    }

    [TestMethod]
    public async Task DownloadArchiveAsync_CanceledDuringDownload_DisposesArchiveWithoutCompletingProgress()
    {
        using var fixture = new DownloadFixture();
        var bytes = new byte[16384];
        using var client = new HttpClient(new DownloadResponseHandler(fixture, CreateManifest(bytes), bytes, true));
        using var cancellation = new CancellationTokenSource();
        var archive = KitopiaPaths.GetTempFilePath($"kitopia-download-{Guid.NewGuid():N}.zip");
        long lastDownloaded = 0;
        try
        {
            await Assert.ThrowsAsync<OperationCanceledException>(() => PluginNetworkService.DownloadArchiveAsync(
                "progress_test", "1.0.0", archive, client, (downloaded, _) =>
                {
                    lastDownloaded = downloaded;
                    if (downloaded > 0) cancellation.Cancel();
                }, cancellation.Token, fixture.Manager));
            Assert.IsTrue(lastDownloaded > 0 && lastDownloaded < 16384);
            Assert.IsFalse(File.Exists(archive));
        }
        finally
        {
            File.Delete(archive);
            File.Delete(archive + ".part");
            File.Delete(archive + ".etag");
        }
    }

    [TestMethod]
    public async Task DownloadArchiveAsync_CleanupDenied_PreservesFailureAndAllowsRetry()
    {
        using var fixture = new DownloadFixture();
        var manifest = CreateManifest([1]);
        var part = Path.Combine(KitopiaPaths.GetTempFilePath("Downloads"), $"{manifest.ArtifactId:N}-{manifest.Sha256}.part");
        var archive = KitopiaPaths.GetTempFilePath($"retry-{Guid.NewGuid():N}.zip");
        Directory.CreateDirectory(part);
        try
        {
            using var bad = new HttpClient(new DownloadResponseHandler(fixture, manifest, [1, 2]));
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => PluginNetworkService.DownloadArchiveAsync(
                "progress_test", "1.0.0", archive, bad, null, default, fixture.Manager));
            Assert.AreEqual(DownloadState.Failed, fixture.Manager.Tasks.Single().State);
            Directory.Delete(part);
            using var good = new HttpClient(new DownloadResponseHandler(fixture, manifest, [1]));
            await PluginNetworkService.DownloadArchiveAsync("progress_test", "1.0.0", archive, good, null, default, fixture.Manager);
            Assert.AreEqual(DownloadState.Completed, fixture.Manager.Tasks.Single().State);
        }
        finally
        {
            if (Directory.Exists(part)) Directory.Delete(part);
            File.Delete(archive);
        }
    }

    [TestMethod]
    public async Task DownloadArchiveAsync_FailedResponse_DoesNotCreateArchiveOrReportProgress()
    {
        using var fixture = new DownloadFixture();
        using var client = new HttpClient(new DownloadResponseHandler(fixture, CreateManifest([1]), [1])
        {
            ManifestStatus = HttpStatusCode.BadGateway
        });
        var archive = KitopiaPaths.GetTempFilePath($"kitopia-download-{Guid.NewGuid():N}.zip");
        try
        {
            await Assert.ThrowsExactlyAsync<HttpRequestException>(() => PluginNetworkService.DownloadArchiveAsync(
                "progress_test", "1.0.0", archive, client, (_, _) => Assert.Fail("Failed requests must not report progress."),
                CancellationToken.None, fixture.Manager));
            Assert.IsFalse(File.Exists(archive));
        }
        finally
        {
            File.Delete(archive);
        }
    }

    [TestMethod]
    [DataRow(true, false, false, CpuArchitecture.X64, "win-x64")]
    [DataRow(true, false, false, CpuArchitecture.Arm64, "win-arm64")]
    [DataRow(false, true, false, CpuArchitecture.X64, "osx-x64")]
    [DataRow(false, true, false, CpuArchitecture.Arm64, "osx-arm64")]
    [DataRow(false, false, true, CpuArchitecture.X64, "linux-x64")]
    [DataRow(false, false, true, CpuArchitecture.Arm64, "linux-arm64")]
    public void GetRuntimeIdentifier_MapsOsAndArchitectureToCanonicalTargets(
        bool isWindows,
        bool isMacOS,
        bool isLinux,
        CpuArchitecture architecture,
        string expected)
    {
        Assert.AreEqual(expected, PluginNetworkService.GetRuntimeIdentifier(isWindows, isMacOS, isLinux, architecture));
    }

    [TestMethod]
    [DataRow(new[] { "win-x64" }, "win-x64", false, true)]
    [DataRow(new[] { "win-x64" }, "win-arm64", false, false)]
    [DataRow(new[] { "win-arm64" }, "win-arm64", false, true)]
    [DataRow(new[] { "win-x64", "win-arm64" }, "win-arm64", false, true)]
    [DataRow(new[] { "windows" }, "win-x64", false, true)]
    [DataRow(new[] { "windows" }, "win-arm64", false, false)]
    [DataRow(new[] { "macos" }, "osx-x64", false, true)]
    [DataRow(new[] { "macos" }, "osx-arm64", false, false)]
    [DataRow(new[] { "linux" }, "linux-x64", false, true)]
    [DataRow(new[] { "linux" }, "linux-arm64", false, false)]
    [DataRow(new[] { "4" }, "win-arm64", false, true)]
    [DataRow(new string[0], "win-x64", false, false)]
    [DataRow(new string[0], "win-x64", true, true)]
    [DataRow(new[] { "freebsd-x64" }, "win-x64", true, false)]
    public void SupportsRuntimeIdentifier_EnforcesExactArchitectureAndLegacyRules(
        string[] platforms,
        string currentRid,
        bool allowEmpty,
        bool expected)
    {
        Assert.AreEqual(expected, PluginNetworkService.SupportsRuntimeIdentifier(platforms, currentRid, allowEmpty));
    }

    [TestMethod]
    [DataRow("win-x64", "Windows x64")]
    [DataRow("win-arm64", "Windows ARM64")]
    [DataRow("osx-x64", "macOS x64")]
    [DataRow("osx-arm64", "macOS ARM64")]
    [DataRow("linux-x64", "Linux x64")]
    [DataRow("linux-arm64", "Linux ARM64")]
    [DataRow("windows", "Windows x64")]
    [DataRow("macos", "macOS x64")]
    [DataRow("linux", "Linux x64")]
    [DataRow("freebsd-x64", "freebsd-x64")]
    public void FormatPlatformName_FormatsCanonicalAndLegacyIdentifiers(string platform, string expected)
    {
        Assert.AreEqual(expected, PluginInfoUiHelper.FormatPlatformName(platform));
    }

    [TestMethod]
    public async Task DownloadArchiveAsync_RequestsCurrentRuntimeIdentifierRoute()
    {
        var bytes = new byte[] { 1, 2, 3, 4 };
        using var fixture = new DownloadFixture(new AccountServiceTests.FakeAccountService { CurrentToken = "plugin-test" });
        var manifest = CreateManifest(bytes) with { NameSign = "demo", Version = "1.2.3" };
        using var handler = new DownloadResponseHandler(fixture, manifest, bytes);
        using var client = new HttpClient(handler);
        var archive = KitopiaPaths.GetTempFilePath($"kitopia-rid-{Guid.NewGuid():N}.zip");
        try
        {
            var result = await PluginNetworkService.DownloadArchiveAsync(
                "demo", "1.2.3", archive, client, null, CancellationToken.None, fixture.Manager);
            Assert.AreEqual(manifest, result);
            Assert.AreEqual(
                $"/api/v1/plugin/manifest/{PluginNetworkService.GetCurrentRuntimeIdentifier()}/demo/1.2.3",
                handler.ManifestPath);
            Assert.AreEqual("Bearer plugin-test", handler.Authorization);
            Assert.AreEqual(1, handler.ContentRequests);
        }
        finally
        {
            File.Delete(archive);
        }
    }

    [TestMethod]
    public async Task GetLatestCompatibleVersionAsync_SkipsNewerIncompatibleAndDraftReleases()
    {
        const string payload = """
            {
              "flag": true,
              "data": [
                { "id": 3, "version": "3.0.0", "availablePlatforms": ["win-arm64"], "canDownload": false },
                { "id": 2, "version": "2.0.0", "availablePlatforms": ["win-x64"], "canDownload": true },
                { "id": 1, "version": "1.2.0", "availablePlatforms": ["win-arm64"], "canDownload": true },
                { "id": 0, "version": "1.1.0", "availablePlatforms": ["win-arm64"], "canDownload": true }
              ]
            }
            """;
        using var handler = new JsonResponseHandler(HttpStatusCode.OK, payload);
        using var client = new HttpClient(handler);

        var latest = await PluginNetworkService.GetLatestCompatibleVersionAsync("demo", "win-arm64", client);

        Assert.AreEqual("1.2.0", latest);
        Assert.AreEqual("/api/v1/plugin/versions/win-arm64/demo", handler.RequestUri?.PathAndQuery);
    }

    [TestMethod]
    public void VersionDetail_CanDownloadOnCurrentPlatform_RequiresMatchingArchitecture()
    {
        var currentRid = PluginNetworkService.GetCurrentRuntimeIdentifier();
        var incompatibleRid = currentRid == "win-arm64" ? "win-x64" : "win-arm64";

        Assert.IsTrue(new VersionDetail
        {
            Version = "1.0.0",
            CanDownload = true,
            AvailablePlatforms = [currentRid]
        }.CanDownloadOnCurrentPlatform);

        Assert.IsFalse(new VersionDetail
        {
            Version = "1.0.0",
            CanDownload = true,
            AvailablePlatforms = [incompatibleRid]
        }.CanDownloadOnCurrentPlatform);

        Assert.IsFalse(new VersionDetail
        {
            Version = "1.0.0",
            CanDownload = true,
            AvailablePlatforms = []
        }.CanDownloadOnCurrentPlatform);

        Assert.IsFalse(new VersionDetail
        {
            Version = "1.0.0",
            CanDownload = false,
            AvailablePlatforms = [currentRid]
        }.CanDownloadOnCurrentPlatform);
    }

    [TestMethod]
    [DataRow("name")]
    [DataRow("version")]
    [DataRow("rid")]
    [DataRow("empty")]
    public async Task DownloadPackageAsync_MismatchedManifest_RejectsBeforeContent(string mismatch)
    {
        using var fixture = new DownloadFixture();
        var manifest = CreateManifest([1]);
        manifest = mismatch switch
        {
            "name" => manifest with { NameSign = "other" },
            "version" => manifest with { Version = "1.0.1" },
            "rid" => manifest with { RuntimeIdentifier = manifest.RuntimeIdentifier == "win-x64" ? "win-arm64" : "win-x64" },
            _ => manifest
        };
        using var handler = new DownloadResponseHandler(fixture, manifest, [1])
        {
            ManifestStatus = mismatch == "empty" ? HttpStatusCode.NoContent : HttpStatusCode.OK
        };
        using var client = new HttpClient(handler);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => PluginNetworkService.DownloadPackageAsync(
            "progress_test", "1.0.0", manager: fixture.Manager, client: client));
        Assert.AreEqual(0, handler.ContentRequests);
    }

    [TestMethod]
    [DataRow("../outside")]
    [DataRow(@"sub\..\outside")]
    [DataRow("/absolute")]
    [DataRow("data:stream")]
    [DataRow("symlink")]
    [DataRow("too-many")]
    public async Task DownloadPackageAsync_UnsafeSignedArchive_RejectsBeforeActivation(string entryName)
    {
        using var fixture = new DownloadFixture();
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
        {
            var entry = zip.CreateEntry(entryName);
            if (entryName == "symlink") entry.ExternalAttributes = unchecked((int)0xA1FF0000);
            if (entryName == "too-many")
                for (var i = 0; i < 10_000; i++) zip.CreateEntry($"empty-{i}");
        }
        var bytes = stream.ToArray();
        using var handler = new DownloadResponseHandler(fixture, CreateManifest(bytes), bytes);
        using var client = new HttpClient(handler);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => PluginNetworkService.DownloadPackageAsync(
            "progress_test", "1.0.0", manager: fixture.Manager, client: client));
        Assert.AreEqual(1, handler.ContentRequests);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task DownloadPackageAsync_VerifiedArchive_StillChecksInnerManifest(bool correctIdentity)
    {
        using var fixture = new DownloadFixture();
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
        {
            zip.CreateEntryFromFile(typeof(PluginNetworkServiceTests).Assembly.Location, "entry.dll");
            zip.CreateEntry("avatar.png");
            using var output = zip.CreateEntry("manifest.json").Open();
            JsonSerializer.Serialize(output, new PluginManifest
            {
                Name = "Test", NameSign = correctIdentity ? "progress_test" : "other", Version = "1.0.0",
                Main = "entry.dll", Description = "Test", Dependencies = [],
                SupportedPlatforms = [PluginNetworkService.GetCurrentRuntimeIdentifier()]
            });
        }
        var bytes = stream.ToArray();
        using var handler = new DownloadResponseHandler(fixture, CreateManifest(bytes), bytes);
        using var client = new HttpClient(handler);
        var download = PluginNetworkService.DownloadPackageAsync("progress_test", "1.0.0", manager: fixture.Manager, client: client);
        if (correctIdentity)
        {
            using var package = await download;
            Assert.AreEqual("progress_test", package.Info.PluginBaseInfo.NameSign);
        }
        else await Assert.ThrowsExactlyAsync<InvalidDataException>(() => download);
        Assert.AreEqual(1, handler.ContentRequests);
    }

    private static ArtifactManifest CreateManifest(byte[] bytes) => new(Guid.NewGuid(), "plugin", "1.0.0", 1,
        PluginNetworkService.GetCurrentRuntimeIdentifier(), "plugin.zip", bytes.LongLength,
        Convert.ToHexStringLower(SHA256.HashData(bytes)), DateTimeOffset.UtcNow)
    {
        NameSign = "progress_test", PluginId = 1
    };

    private sealed class DownloadResponseHandler(DownloadFixture fixture, ArtifactManifest manifest, byte[] bytes,
        bool? hasContentLength = null) : HttpMessageHandler
    {
        public HttpStatusCode ManifestStatus { get; init; } = HttpStatusCode.OK;
        public string? ManifestPath { get; private set; }
        public string? Authorization { get; private set; }
        public int ContentRequests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.AreEqual(HttpMethod.Get, request.Method);
            var path = request.RequestUri!.PathAndQuery;
            HttpResponseMessage response;
            if (path == "/api/v1/download/trust") response = fixture.TrustResponse();
            else if (path.StartsWith("/api/v1/plugin/manifest/", StringComparison.Ordinal))
            {
                ManifestPath = path;
                Authorization = request.Headers.Authorization?.ToString();
                response = ManifestStatus == HttpStatusCode.OK
                    ? fixture.ManifestResponse(manifest) : new HttpResponseMessage(ManifestStatus);
            }
            else
            {
                Assert.AreEqual($"/api/v1/download/content/{manifest.ArtifactId}", path);
                ContentRequests++;
                HttpContent content = hasContentLength is null
                    ? new ByteArrayContent(bytes) : new StreamContent(new DownloadStream(bytes));
                if (hasContentLength == true) content.Headers.ContentLength = bytes.Length;
                response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
                response.Headers.ETag = new EntityTagHeaderValue($"\"sha256-{manifest.Sha256}\"");
            }
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    private sealed class DownloadStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(110, cancellationToken);
            return await base.ReadAsync(buffer[..Math.Min(buffer.Length, 4096)], cancellationToken);
        }
    }

    private sealed class AvatarResponseHandler(HttpStatusCode statusCode, byte[] bytes) : HttpMessageHandler
    {
        public Uri? RequestUri { get; private set; }
        public string? Authorization { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestUri = request.RequestUri;
            Authorization = request.Headers.Authorization?.ToString();
            var content = new ByteArrayContent(bytes);
            content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            return Task.FromResult(new HttpResponseMessage(statusCode) { Content = content });
        }
    }

    private sealed class JsonResponseHandler(HttpStatusCode statusCode, string json) : HttpMessageHandler
    {
        public Uri? RequestUri { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestUri = request.RequestUri;
            return Task.FromResult(new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
            });
        }
    }
}
