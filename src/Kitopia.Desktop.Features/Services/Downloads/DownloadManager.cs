using System.Runtime.CompilerServices;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Kitopia.Desktop.Features.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using Kitopia.Desktop.Features.Utils;
using Kitopia.Feature.Downloads;

namespace Kitopia.Desktop.Features.Services.Downloads;

public enum DownloadState { Queued, Downloading, Paused, Verifying, Completed, Failed, Canceled }

public sealed class DownloadTask
{
    private readonly object _gate = new();
    private readonly CancellationTokenSource _cancellation = new();
    private TaskCompletionSource _resume = CompletedSignal();
    private long _received;
    private long _total;
    private double _bytesPerSecond;
    private DownloadState _state = DownloadState.Queued;
    private string? _error;

    internal DownloadTask(ArtifactManifest manifest, string destination)
    {
        Destination = destination;
        Id = manifest.ArtifactId;
        FileName = manifest.FileName;
        Kind = manifest.Kind;
        _total = manifest.FileSize;
    }

    internal string Destination { get; }
    public Guid Id { get; }
    public string FileName { get; }
    public string Kind { get; }
    public long Received { get { lock (_gate) return _received; } }
    public long Total { get { lock (_gate) return _total; } }
    public double BytesPerSecond { get { lock (_gate) return _bytesPerSecond; } }
    public DownloadState State { get { lock (_gate) return _state; } }
    public string? Error { get { lock (_gate) return _error; } }
    internal CancellationToken CancellationToken => _cancellation.Token;

    public void Pause()
    {
        lock (_gate)
        {
            if (_state != DownloadState.Downloading) return;
            _resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _state = DownloadState.Paused;
        }
    }

    public void Resume()
    {
        lock (_gate)
        {
            if (_state != DownloadState.Paused) return;
            _state = DownloadState.Downloading;
            _resume.TrySetResult();
        }
    }

    public void Cancel() => _cancellation.Cancel();

    internal async ValueTask WaitIfPausedAsync(CancellationToken cancellationToken)
    {
        Task signal;
        lock (_gate) signal = _resume.Task;
        await signal.WaitAsync(cancellationToken);
    }

    internal void SetState(DownloadState value, string? error = null)
    {
        lock (_gate)
        {
            if (_state == DownloadState.Paused && value == DownloadState.Queued) return;
            _state = value;
            _error = error;
        }
    }

    internal void SetProgress(long received, long total, double bytesPerSecond)
    {
        lock (_gate) { _received = received; _total = total; _bytesPerSecond = bytesPerSecond; }
    }

    private static TaskCompletionSource CompletedSignal()
    {
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        signal.SetResult();
        return signal;
    }
}

public sealed class DownloadManager : IDisposable
{
    private const long MaximumEnvelopeBytes = 512 * 1024;
    private static readonly JsonSerializerOptions ResponseJson = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    private readonly object _gate = new();
    private readonly List<DownloadTask> _tasks = [];
    private sealed record VerifiedRelease(Uri Origin, SignedEnvelope Envelope, HttpClient Client);
    private readonly ConditionalWeakTable<ArtifactManifest, VerifiedRelease> _verified = new();
    private readonly SemaphoreSlim _concurrency = new(3, 3);
    private readonly ArtifactProtocol _protocol;
    private readonly string _policyVersionPath;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly string _cacheDirectory = KitopiaPaths.GetTempFilePath("Downloads");

    internal IAccountService? Account { get; }

    public DownloadManager(byte[] pinnedRootCertificate, string policyVersionPath, IAccountService? account = null)
    {
        Account = account;
        _protocol = new ArtifactProtocol(pinnedRootCertificate);
        _policyVersionPath = Path.GetFullPath(policyVersionPath);
    }

    public event Action? Changed;
    public IReadOnlyList<DownloadTask> Tasks { get { lock (_gate) return _tasks.ToArray(); } }

    public void PauseAll() { foreach (var task in Tasks) task.Pause(); PublishChanged(); }
    public void ResumeAll() { foreach (var task in Tasks) task.Resume(); PublishChanged(); }

    public async Task<ArtifactManifest?> GetManifestAsync(HttpClient client, HttpRequestMessage request,
        string kind, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(request);
        var requestUri = request.RequestUri ?? throw new InvalidOperationException("Manifest request has no URI.");
        if (requestUri.Scheme != Uri.UriSchemeHttps && !requestUri.IsLoopback)
            throw new InvalidOperationException("Release manifests must be fetched over HTTPS.");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        EnsureSameOrigin(requestUri, response.RequestMessage?.RequestUri);
        if (response.StatusCode == HttpStatusCode.NoContent) return null;
        response.EnsureSuccessStatusCode();
        var envelope = await ReadEnvelopeAsync(response, cancellationToken);
        var policy = await GetPolicyAsync(client, requestUri, cancellationToken);
        var manifest = _protocol.Verify(envelope, kind, policy);
        _verified.Add(manifest, new VerifiedRelease(requestUri, envelope, client));
        return manifest;
    }

    private async Task<TrustPolicy> GetPolicyAsync(HttpClient client, Uri requestUri, CancellationToken cancellationToken)
    {
        var policyUri = new Uri(requestUri.GetLeftPart(UriPartial.Authority) + "/api/v1/download/trust");
        using var policyRequest = new HttpRequestMessage(HttpMethod.Get, policyUri);
        using var policyResponse = await client.SendAsync(policyRequest, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        EnsureSameOrigin(policyUri, policyResponse.RequestMessage?.RequestUri);
        policyResponse.EnsureSuccessStatusCode();
        var policyEnvelope = await ReadEnvelopeAsync(policyResponse, cancellationToken);
        var policy = _protocol.VerifyPolicy(policyEnvelope);
        lock (_gate) ValidateSequence(_policyVersionPath, policy.Version);
        return policy;
    }

    public async Task DownloadAsync(HttpClient client, ArtifactManifest manifest, string destination,
        Action<long, long?>? reportProgress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(manifest);
        if (manifest.Publication == "private" && string.IsNullOrWhiteSpace(Account?.CurrentToken))
            throw new UnauthorizedAccessException("Sign in before downloading this private resource.");
        if (!_verified.TryGetValue(manifest, out var release) || release.Client != client)
            throw new CryptographicException("Download requires a verified manifest.");
        var fullPath = Path.GetFullPath(destination);
        var tempRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(KitopiaPaths.TempDirectory)) + Path.DirectorySeparatorChar;
        if (!fullPath.StartsWith(tempRoot, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidOperationException("Verified downloads must remain under Kitopia's temporary directory.");
        var directory = Path.GetDirectoryName(fullPath)!;
        Directory.CreateDirectory(directory);
        Directory.CreateDirectory(_cacheDirectory);
        var partPath = Path.Combine(_cacheDirectory, $"{manifest.ArtifactId:N}-{manifest.Sha256}.part");
        var task = new DownloadTask(manifest, fullPath);
        lock (_gate)
        {
            if (_tasks.Any(item => item.Id == task.Id && item.State is not (DownloadState.Completed or DownloadState.Failed or DownloadState.Canceled)))
                throw new InvalidOperationException("This artifact is already downloading.");
            _tasks.RemoveAll(item => item.Id == task.Id);
            _tasks.Insert(0, task);
        }
        PublishChanged();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, task.CancellationToken, _shutdown.Token);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
        timeout.CancelAfter(TimeSpan.FromMinutes(30));
        try
        {
            await _concurrency.WaitAsync(timeout.Token);
            try
            {
                for (var attempt = 0; ; attempt++)
                {
                    try
                    {
                        await DownloadCoreAsync(client, release.Origin, manifest, fullPath, partPath, task, reportProgress, timeout.Token);
                        break;
                    }
                    catch (Exception error) when (attempt < 3 && error is HttpRequestException { StatusCode: null } or HttpIOException)
                    {
                        task.SetState(DownloadState.Queued);
                        PublishChanged();
                        await Task.Delay(TimeSpan.FromSeconds(1 << attempt), timeout.Token);
                        await task.WaitIfPausedAsync(timeout.Token);
                    }
                }
            }
            finally { _concurrency.Release(); }
            task.SetState(DownloadState.Completed);
            PublishChanged();
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            TryDeleteTemporary(partPath);
            task.SetState(DownloadState.Canceled);
            PublishChanged();
            throw;
        }
        catch (Exception ex)
        {
            if (ex is CryptographicException or InvalidDataException) TryDeleteTemporary(partPath);
            task.SetState(DownloadState.Failed, ex.Message);
            PublishChanged();
            throw;
        }
    }

    internal static void TryDeleteTemporary(string path, bool directory = false)
    {
        try
        {
            if (!directory) File.Delete(path);
            else if (Directory.Exists(path)) Directory.Delete(path, true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            LogManager.Logger.Warning(error, "无法清理下载临时文件 {Path}", path);
        }
    }

    private async Task DownloadCoreAsync(HttpClient client, Uri origin, ArtifactManifest manifest, string fullPath,
        string partPath, DownloadTask task, Action<long, long?>? reportProgress, CancellationToken cancellationToken)
    {
        var token = manifest.Kind == "client" ? null : Account?.CurrentToken;
        if (manifest.Publication == "private" && string.IsNullOrWhiteSpace(token))
            throw new UnauthorizedAccessException("Sign in before downloading this private resource.");
        if (File.Exists(fullPath))
        {
            task.SetState(DownloadState.Verifying);
            await using var existing = await OpenVerifiedAsync(fullPath, manifest, cancellationToken);
            task.SetProgress(existing.Length, existing.Length, 0);
            reportProgress?.Invoke(manifest.FileSize, manifest.FileSize);
            return;
        }

        var contentUri = new UriBuilder(origin) { Path = $"/api/v1/download/content/{manifest.ArtifactId:D}", Query = "" }.Uri;
        var existingLength = File.Exists(partPath) ? new FileInfo(partPath).Length : 0;
        if (existingLength >= manifest.FileSize || existingLength > 0 && File.GetLastWriteTimeUtc(partPath) < DateTime.UtcNow.AddDays(-1))
        {
            // FileMode.Create below truncates a stale part without requiring a successful delete.
            existingLength = 0;
        }
        using var request = new HttpRequestMessage(HttpMethod.Get, contentUri);
        if (!string.IsNullOrWhiteSpace(token)) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var expectedEtag = $"\"sha256-{manifest.Sha256.ToLowerInvariant()}\"";
        if (existingLength > 0)
        {
            request.Headers.Range = new RangeHeaderValue(existingLength, null);
            request.Headers.IfRange = new RangeConditionHeaderValue(new EntityTagHeaderValue(expectedEtag));
        }
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        EnsureSameOrigin(contentUri, response.RequestMessage?.RequestUri);
        response.EnsureSuccessStatusCode();
        var responseEtag = response.Headers.ETag?.ToString();
        if (responseEtag != expectedEtag) throw new InvalidDataException("The download ETag does not match the signed file hash.");
        if (response.StatusCode == HttpStatusCode.OK) existingLength = 0;
        if (existingLength > 0)
        {
            if (response.StatusCode != HttpStatusCode.PartialContent || response.Content.Headers.ContentRange?.From != existingLength ||
                response.Content.Headers.ContentRange?.To != manifest.FileSize - 1 || response.Content.Headers.ContentRange?.Unit != "bytes" ||
                response.Content.Headers.ContentRange?.Length != manifest.FileSize)
                throw new InvalidDataException("The server returned an invalid resumed-download range.");
        }
        else if (response.StatusCode != HttpStatusCode.OK)
        {
            throw new InvalidDataException("The server returned an unexpected partial response.");
        }
        var totalResponseLength = response.Content.Headers.ContentLength;
        if (totalResponseLength.HasValue && totalResponseLength != manifest.FileSize - existingLength)
            throw new InvalidDataException("The download response size does not match the signed release.");
        cancellationToken.ThrowIfCancellationRequested();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        if (existingLength > 0)
        {
            await using var prior = new FileStream(partPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var buffer = new byte[81920];
            int priorRead;
            while ((priorRead = await prior.ReadAsync(buffer, cancellationToken)) > 0) hash.AppendData(buffer, 0, priorRead);
        }
        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using var output = new FileStream(partPath, existingLength == 0 ? FileMode.Create : FileMode.Append,
            FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        task.SetState(DownloadState.Downloading);
        PublishChanged();
        var received = existingLength;
        var watch = Stopwatch.StartNew();
        var lastReport = Stopwatch.GetTimestamp();
        var bufferOut = new byte[81920];
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        while (true)
        {
            await task.WaitIfPausedAsync(cancellationToken);
            idle.CancelAfter(TimeSpan.FromSeconds(30));
            int read;
            try { read = await input.ReadAsync(bufferOut, idle.Token); }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                throw new HttpRequestException("No download data for 30 seconds.", ex);
            }
            idle.CancelAfter(Timeout.InfiniteTimeSpan);
            if (read == 0) break;
            if (received + read > manifest.FileSize) throw new InvalidDataException("The server returned more bytes than the signed file size.");
            await output.WriteAsync(bufferOut.AsMemory(0, read), cancellationToken);
            hash.AppendData(bufferOut, 0, read);
            received += read;
            if (Stopwatch.GetElapsedTime(lastReport).TotalMilliseconds >= 100)
            {
                task.SetProgress(received, manifest.FileSize, (received - existingLength) / Math.Max(watch.Elapsed.TotalSeconds, 0.001));
                reportProgress?.Invoke(received, manifest.FileSize);
                lastReport = Stopwatch.GetTimestamp();
                PublishChanged();
            }
        }
        await output.DisposeAsync();
        task.SetState(DownloadState.Verifying);
        PublishChanged();
        if (received != manifest.FileSize) throw new HttpIOException(HttpRequestError.ResponseEnded, "Incomplete release file.");
        if (!CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), Convert.FromHexString(manifest.Sha256)))
            throw new CryptographicException("The downloaded file does not match the signed SHA-256 digest.");
        cancellationToken.ThrowIfCancellationRequested();
        File.Move(partPath, fullPath, true);
        task.SetProgress(received, manifest.FileSize, 0);
        reportProgress?.Invoke(received, manifest.FileSize);
    }

    public async Task<FileStream> OpenVerifiedAsync(string path, ArtifactManifest manifest,
        CancellationToken cancellationToken)
    {
        var fullPath = Path.GetFullPath(path);
        FileStream? stream = null;
        try
        {
            stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length != manifest.FileSize || stream.Length <= 0) throw new InvalidDataException("The verified file size changed.");
            var hash = await SHA256.HashDataAsync(stream, cancellationToken);
            if (!CryptographicOperations.FixedTimeEquals(hash, Convert.FromHexString(manifest.Sha256)))
                throw new CryptographicException("The verified file changed before use.");
            if (!_verified.TryGetValue(manifest, out var release)) throw new CryptographicException("Unknown signed release.");
            var policy = await GetPolicyAsync(release.Client, release.Origin, cancellationToken);
            if (_protocol.Verify(release.Envelope, manifest.Kind, policy) != manifest) throw new CryptographicException();
            if (manifest.Kind == "client")
            {
                lock (_gate) ValidateSequence($"{_policyVersionPath}.{manifest.Channel}.{manifest.RuntimeIdentifier}", manifest.Sequence);
            }
            stream.Position = 0;
            return stream;
        }
        catch (Exception error)
        {
            if (stream is not null) await stream.DisposeAsync();
            // A retry of the same artifact can already own a different destination.
            DownloadTask? task;
            lock (_gate) task = _tasks.Find(item => item.Id == manifest.ArtifactId && item.Destination == fullPath &&
                item.State == DownloadState.Completed);
            if (task is not null)
            {
                if (error is OperationCanceledException && cancellationToken.IsCancellationRequested)
                    task.SetState(DownloadState.Canceled);
                else
                    task.SetState(DownloadState.Failed, error.Message);
                PublishChanged();
            }
            throw;
        }
    }

    private static async Task<SignedEnvelope> ReadEnvelopeAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength is > MaximumEnvelopeBytes)
            throw new InvalidDataException("The signed response exceeds its size limit.");
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var bounded = new MemoryStream((int)(response.Content.Headers.ContentLength ?? 0));
        var buffer = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken)) > 0)
        {
            if (bounded.Length + read > MaximumEnvelopeBytes) throw new InvalidDataException("The signed response exceeds its size limit.");
            bounded.Write(buffer, 0, read);
        }
        using var document = JsonDocument.Parse(bounded.GetBuffer().AsMemory(0, (int)bounded.Length),
            new JsonDocumentOptions { MaxDepth = 8, CommentHandling = JsonCommentHandling.Disallow });
        if (!document.RootElement.TryGetProperty("flag", out var flag) || flag.ValueKind != JsonValueKind.True ||
            !document.RootElement.TryGetProperty("data", out var data)) throw new InvalidDataException("The server did not return a signed release envelope.");
        return data.Deserialize<SignedEnvelope>(ResponseJson) ?? throw new JsonException("Empty signed release envelope.");
    }

    private static void ValidateSequence(string path, long version)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        long previous = 0;
        if (File.Exists(path) &&
            !long.TryParse(File.ReadAllText(path), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out previous))
            throw new InvalidDataException("The stored release trust version is invalid.");
        if (version < previous) throw new CryptographicException("The signed release trust policy is older than the one already accepted.");
        if (version == previous) return;
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, version.ToString(System.Globalization.CultureInfo.InvariantCulture));
        File.Move(temporary, path, true);
    }

    private static void EnsureSameOrigin(Uri expected, Uri? actual)
    {
        if (actual is null || !string.Equals(expected.Scheme, actual.Scheme, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(expected.Host, actual.Host, StringComparison.OrdinalIgnoreCase) || expected.Port != actual.Port)
            throw new InvalidDataException("The download endpoint redirected to another origin.");
    }

    private void PublishChanged() => Changed?.Invoke();

    public void Dispose()
    {
        _shutdown.Cancel();
        _shutdown.Dispose();
        _concurrency.Dispose();
        _protocol.Dispose();
    }
}

public static class DesktopDownloads
{
    private static readonly Lazy<DownloadManager> Instance = new(CreateManager, LazyThreadSafetyMode.ExecutionAndPublication);
    public static DownloadManager Manager => Instance.Value;
    internal static IAccountService? Account => ServiceManager.Services?.GetService<IAccountService>();

    private static DownloadManager CreateManager()
    {
        using var resource = typeof(ArtifactProtocol).Assembly.GetManifestResourceStream("Kitopia.Feature.Downloads.Root.der")
            ?? throw new InvalidOperationException("This build has no pinned Kitopia release root certificate.");
        using var bytes = new MemoryStream();
        resource.CopyTo(bytes);
        return new DownloadManager(bytes.ToArray(), Path.Combine(KitopiaPaths.ConfigsDirectory, "download-trust.version"), Account);
    }
}
