using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using Kitopia.Feature.Downloads;
using NuGet.Versioning;
using Octokit;
using Serilog;

internal sealed class GitHubDraftRelease
{
    internal const string Owner = "Maklith";
    internal const string Repository = "Kitopia";
    internal const string UniversalApk = "Kitopia.Mobile_android-universal.apk";
    private readonly GitHubClient _client;
    private readonly Dictionary<string, (int Id, long Size, string Sha256, string Path)> _uploads = new(StringComparer.Ordinal);
    internal Release Draft { get; }

    private GitHubDraftRelease(GitHubClient client, Release draft)
    {
        _client = client;
        Draft = draft;
    }

    internal static async Task<GitHubDraftRelease> CreateAsync(GitHubClient client, string version, string commit,
        Func<IReadOnlyList<RepositoryTag>, Task<string>> prepareNotes)
    {
        if (commit is not { Length: 40 } || !commit.All(Uri.IsHexDigit))
            throw new InvalidOperationException("A full Git commit SHA is required to create a release.");
        var prerelease = NuGetVersion.Parse(version).IsPrerelease;
        var tags = await client.Repository.GetAllTags(Owner, Repository);
        var releases = await client.Repository.Release.GetAll(Owner, Repository);
        if (tags.Any(tag => tag.Name == version) || releases.Any(r => r.TagName == version && !r.Draft))
        {
            Log.Information("Skipping package build because GitHub tag or release {Version} already exists", version);
            return null;
        }

        var existing = releases.FirstOrDefault(r => r.TagName == version);
        if (existing != null)
            throw new InvalidOperationException($"Draft {existing.Id} already exists for {version} at {existing.TargetCommitish}. " +
                "Wait for active builds to finish. Confirm there is no public release or tag, verify the failed run's " +
                "draft ID and commit, then discard only that draft in GitHub Releases and rerun the original workflow.");

        var body = await prepareNotes(tags);
        var draft = await client.Repository.Release.Create(Owner, Repository, new NewRelease(version)
        {
            Name = version, TargetCommitish = commit, Prerelease = prerelease, Draft = true, Body = body
        });
        if (draft.Id <= 0 || !draft.Draft || draft.TagName != version || draft.Name != version ||
            draft.TargetCommitish != commit || draft.Prerelease != prerelease || draft.Body != body)
            throw new InvalidOperationException("GitHub did not return the expected draft release.");
        Log.Information("Created GitHub draft {Id} for {Version} at {Commit}. Publication requires all verified assets.",
            draft.Id, version, commit);
        return new GitHubDraftRelease(client, draft);
    }

    internal async Task<(long Size, string Sha256)> UploadAsync(string path)
    {
        var name = Path.GetFileName(path);
        using var stream = File.OpenRead(path);
        var size = stream.Length;
        if (size == 0 || _uploads.ContainsKey(name))
            throw new InvalidDataException($"Empty or duplicate release asset: {name}.");
        var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream));
        stream.Position = 0;
        var asset = await _client.Repository.Release.UploadAsset(Draft, new ReleaseAssetUpload
        {
            FileName = name, ContentType = "application/octet-stream", RawData = stream
        });
        if (asset.Id <= 0 || asset.Name != name || asset.State != "uploaded" || asset.Size != size)
            throw new InvalidDataException($"GitHub did not confirm upload of {name}.");
        _uploads.Add(name, (asset.Id, size, hash, path));
        return (size, hash);
    }

    internal async Task PublishAsync(string commit, ArtifactProtocol protocol, TrustPolicy policy, long sequence)
    {
        if (Draft.TargetCommitish != commit)
            throw new InvalidOperationException("HEAD changed during the release build.");
        var prefix = $"Kitopia{Draft.TagName}";
        var required = new HashSet<string>(StringComparer.Ordinal) { $"{prefix}_Installer.exe", UniversalApk };
        foreach (var arch in new[] { "x64", "arm64" })
        {
            var installer = $"{prefix}_win-{arch}_Installer.exe";
            required.Add(installer);
            required.Add(installer + ".manifest.json");
            required.Add($"{prefix}_win-{arch}.zip");
        }
        if (!required.SetEquals(_uploads.Keys))
            throw new InvalidDataException("Incomplete or unexpected release assets. Missing: " +
                string.Join(", ", required.Except(_uploads.Keys)));
        if (_uploads[$"{prefix}_Installer.exe"].Sha256 != _uploads[$"{prefix}_win-x64_Installer.exe"].Sha256)
            throw new InvalidDataException("The legacy installer must match win-x64.");

        foreach (var rid in new[] { "win-x64", "win-arm64" })
        {
            var name = $"{prefix}_{rid}_Installer.exe";
            var installer = _uploads[name];
            var sidecar = _uploads[name + ".manifest.json"];
            var bytes = await File.ReadAllBytesAsync(sidecar.Path);
            if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != sidecar.Sha256)
                throw new InvalidDataException($"The uploaded manifest changed locally for {rid}.");
            var signed = JsonSerializer.Deserialize<SignedEnvelope>(bytes, ArtifactProtocol.Json) ?? throw new JsonException();
            var manifest = protocol.Verify(signed, "client", policy);
            if (manifest.Version != Draft.TagName || manifest.Channel != (Draft.Prerelease ? "prerelease" : "stable") ||
                manifest.RuntimeIdentifier != rid || manifest.FileName != name || manifest.FileSize != installer.Size ||
                manifest.Sha256 != installer.Sha256 || manifest.Sequence != sequence || manifest.ReleaseNotes != Draft.Body)
                throw new InvalidDataException($"Signed manifest does not match the uploaded {rid} installer and release.");
        }

        var assets = await new ApiConnection(_client.Connection).GetAll<AssetWithDigest>(
            new Uri($"repos/{Owner}/{Repository}/releases/{Draft.Id}/assets", UriKind.Relative));
        foreach (var asset in assets)
        {
            if (!required.Remove(asset.Name) || !_uploads.TryGetValue(asset.Name, out var upload) ||
                asset.Id != upload.Id || asset.State != "uploaded" || asset.Size != upload.Size ||
                asset.Digest != "sha256:" + upload.Sha256)
                throw new InvalidDataException($"Unexpected or unverified GitHub asset: {asset.Name}.");
        }
        if (required.Count != 0)
            throw new InvalidDataException("Missing GitHub assets: " + string.Join(", ", required));

        var releases = await _client.Repository.Release.GetAll(Owner, Repository);
        var current = releases.SingleOrDefault(r => r.TagName == Draft.TagName);
        if (current is not { Draft: true } || current.Id != Draft.Id || current.TargetCommitish != commit ||
            current.Prerelease != Draft.Prerelease || current.Body != Draft.Body || current.Name != Draft.Name ||
            (await _client.Repository.GetAllTags(Owner, Repository)).Any(t => t.Name == Draft.TagName))
            throw new InvalidOperationException("The draft changed or a tag appeared during the release build.");

        // GitHub creates the tag when the draft is published. Never create or move a ref separately.
        var published = await _client.Repository.Release.Edit(Owner, Repository, Draft.Id, new ReleaseUpdate
        {
            TagName = Draft.TagName, TargetCommitish = commit, Prerelease = Draft.Prerelease, Draft = false
        });
        // GitHub ignores target_commitish if another writer has already created the tag.
        if (published.Draft || published.Id != Draft.Id || published.TagName != Draft.TagName ||
            published.TargetCommitish != commit || published.Prerelease != Draft.Prerelease ||
            !(await _client.Repository.GetAllTags(Owner, Repository))
                .Any(tag => tag.Name == Draft.TagName && tag.Commit?.Sha == commit))
            throw new InvalidOperationException("Unconfirmed publication. Check the release and tag before retrying.");
        Log.Information("Published GitHub release {Version} at {Commit}", Draft.TagName, commit);
    }

    // Octokit 14's ReleaseAsset does not expose GitHub's digest field.
    private sealed class AssetWithDigest
    {
        public long Id { get; set; }
        public string Name { get; set; }
        public long Size { get; set; }
        public string State { get; set; }
        public string Digest { get; set; }
    }
}
