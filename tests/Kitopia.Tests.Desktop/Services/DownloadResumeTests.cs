using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Kitopia.Desktop.Features.Services.Downloads;
using Kitopia.Desktop.Features.Utils;
using Kitopia.Feature.Downloads;

namespace KitopiaTest.Services;

[TestClass]
public sealed class DownloadResumeTests
{
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task NewDestination_ResumesOrRestarts_AndRejectsRevocationAtHandoff(bool honorRange)
    {
        using var fixture = new DownloadFixture();
        byte[] bytes = [1, 2, 3, 4, 5];
        var release = new ArtifactManifest(Guid.NewGuid(), "plugin", "1.0", 1, "any", "a.zip", bytes.Length,
            Convert.ToHexStringLower(SHA256.HashData(bytes)), DateTimeOffset.UtcNow) { PluginId = 1, NameSign = "test" };
        using var client = new HttpClient(new InterruptedTransfer(fixture, release, bytes, honorRange));
        var manager = fixture.Manager;
        var directory = KitopiaPaths.GetTempFilePath($"resume-{release.ArtifactId:N}");
        var first = Path.Combine(directory, "first", "package.zip");
        var second = Path.Combine(directory, "next", "package.zip");
        async Task<ArtifactManifest> Fetch()
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://localhost/manifest");
            return (await manager.GetManifestAsync(client, request, "plugin", default))!;
        }
        try
        {
            var original = await Fetch();
            await Assert.ThrowsAsync<IOException>(() => manager.DownloadAsync(client, original, first, null, default));
            Assert.IsFalse(File.Exists(first));
            var refreshed = await Fetch();
            await manager.DownloadAsync(client, refreshed, second, null, default);
            CollectionAssert.AreEqual(bytes, await File.ReadAllBytesAsync(second));
            await Assert.ThrowsAsync<FileNotFoundException>(() => manager.OpenVerifiedAsync(first, original, default));
            Assert.AreEqual(DownloadState.Completed, manager.Tasks.Single().State);
            var changes = 0;
            manager.Changed += () => changes++;
            fixture.Policy = fixture.Policy with { Version = 2, RevokedArtifacts = [release.ArtifactId] };
            var error = await Assert.ThrowsAsync<CryptographicException>(() => manager.OpenVerifiedAsync(second, refreshed, default));
            Assert.AreEqual(DownloadState.Failed, manager.Tasks.Single().State);
            Assert.AreEqual(error.Message, manager.Tasks.Single().Error);
            Assert.AreEqual(1, changes);
            fixture.Policy = fixture.Policy with { Version = 1, RevokedArtifacts = [] };
            await Assert.ThrowsAsync<CryptographicException>(() => Fetch());
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(512 * 1024 + 1)]
    public async Task GetManifestAsync_RejectsOversizedBodyEvenWhenLengthIsUnderstated(int declaredLength)
    {
        using var fixture = new DownloadFixture();
        using var client = new HttpClient(new OversizedManifest(declaredLength));
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://localhost/manifest");
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            fixture.Manager.GetManifestAsync(client, request, "plugin", default));
    }

    private sealed class OversizedManifest(int declaredLength) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = new ByteArrayContent(new byte[512 * 1024 + 1]);
            body.Headers.ContentLength = declaredLength;
            return Task.FromResult(new HttpResponseMessage { RequestMessage = request, Content = body });
        }
    }

    [TestMethod]
    public async Task PausedDuringRead_RetryRemainsResumable()
    {
        using var fixture = new DownloadFixture();
        byte[] bytes = [1, 2, 3, 4, 5];
        var release = new ArtifactManifest(Guid.NewGuid(), "plugin", "1.0", 1, "any", "a.zip", bytes.Length,
            Convert.ToHexStringLower(SHA256.HashData(bytes)), DateTimeOffset.UtcNow) { PluginId = 1, NameSign = "test" };
        var manager = fixture.Manager;
        var interrupted = false;
        var state = new TaskCompletionSource<DownloadState>(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.Changed += () =>
        {
            if (interrupted) state.TrySetResult(manager.Tasks.Single().State);
        };
        using var client = new HttpClient(new InterruptedTransfer(fixture, release, bytes, true, () =>
        {
            manager.Tasks.Single().Pause();
            interrupted = true;
        }));
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://localhost/manifest");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var manifest = await manager.GetManifestAsync(client, request, "plugin", timeout.Token);
        var destination = KitopiaPaths.GetTempFilePath($"resume-{release.ArtifactId:N}.zip");
        try
        {
            var transfer = manager.DownloadAsync(client, manifest!, destination, null, timeout.Token);
            var retryState = await state.Task.WaitAsync(timeout.Token);
            manager.Tasks.Single().Resume();
            await transfer;
            Assert.AreEqual(DownloadState.Paused, retryState);
            CollectionAssert.AreEqual(bytes, await File.ReadAllBytesAsync(destination));
        }
        finally { File.Delete(destination); }
    }

    private sealed class InterruptedTransfer(DownloadFixture fixture, ArtifactManifest release, byte[] bytes, bool honorRange,
        Action? pauseDuringRead = null)
        : HttpMessageHandler
    {
        private bool _interrupted;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var tag = new EntityTagHeaderValue($"\"sha256-{release.Sha256}\"");
            HttpResponseMessage result;
            if (request.RequestUri!.AbsolutePath == "/manifest") result = fixture.ManifestResponse(release);
            else if (request.RequestUri.AbsolutePath == "/api/v1/download/trust") result = fixture.TrustResponse();
            else if (!_interrupted)
            {
                _interrupted = true;
                result = new HttpResponseMessage { Content = new StreamContent(new InterruptedStream(bytes[..2], pauseDuringRead)) };
                result.Content.Headers.ContentLength = bytes.Length;
            }
            else
            {
                Assert.AreEqual("bytes=2-", request.Headers.Range?.ToString());
                Assert.AreEqual(tag, request.Headers.IfRange?.EntityTag);
                result = new HttpResponseMessage(honorRange ? HttpStatusCode.PartialContent : HttpStatusCode.OK)
                    { Content = new ByteArrayContent(honorRange ? bytes[2..] : bytes) };
                if (honorRange) result.Content.Headers.ContentRange = new ContentRangeHeaderValue(2, bytes.Length - 1, bytes.Length);
            }
            result.Headers.ETag = tag;
            result.RequestMessage = request;
            return Task.FromResult(result);
        }
    }

    private sealed class InterruptedStream(byte[] prefix, Action? pauseDuringRead) : MemoryStream(prefix)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position != Length) return base.ReadAsync(buffer, cancellationToken);
            if (pauseDuringRead is null) throw new IOException("Transfer interrupted");
            pauseDuringRead();
            throw new HttpIOException(HttpRequestError.ResponseEnded, "Transfer interrupted while paused");
        }
    }
}
