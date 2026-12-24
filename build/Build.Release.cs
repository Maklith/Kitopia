#pragma warning disable SYSLIB5006
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Fallout.Common;
using Fallout.Common.Tools.Git;
using Fallout.Solutions;
using Kitopia.Feature.Downloads;
using NuGet.Versioning;
using Octokit;

partial class Build
{
    Target CreateRelease => _ => _
        .Executes(CreateReleaseAsync);

    async Task CreateReleaseAsync()
    {
        if (!IsRelease)
            throw new InvalidOperationException("GitHubToken is required to prepare a GitHub draft release.");
        var client = new GitHubClient(new ProductHeaderValue("Kitopia"))
        {
            Credentials = new Credentials(GitHubToken)
        };
        var version = AvaloniaProject.GetProperty("Version");
        var commit = GitTasks.GitCurrentCommit();
        Release = await GitHubDraftRelease.CreateAsync(client, version, commit, async tags =>
        {
            var currentVersion = NuGetVersion.Parse(version);
            var body = await BuildReleaseNotesAsync(client, tags, currentVersion, commit);
            // Fail early on invalid signing material. Publication re-verifies both actual uploaded manifests.
            SignInstaller(version, currentVersion.IsPrerelease, body, "win-x64", 1, new string('0', 64));
            return body;
        });
    }

    Target PublishStagedRelease => _ => _
        .Executes(async () =>
        {
            // Missing or expired workflow artifacts must not leave a draft blocking retries.
            var staging = ArtifactsDirectory / "release";
            var apk = staging / GitHubDraftRelease.UniversalApk;
            ValidateUniversalApk(apk);
            var version = AvaloniaProject.GetProperty("Version");
            var packages = new[] { "win-x64", "win-arm64" }.Select(runtime =>
            {
                var prefix = $"Kitopia{version}_{runtime}";
                var archive = staging / (prefix + ".zip");
                var installer = staging / (prefix + "_Installer.exe");
                if (new FileInfo(archive).Length == 0 || new FileInfo(installer).Length == 0)
                    throw new InvalidDataException($"Empty staged ZIP or installer for {runtime}.");
                return (runtime, archive, installer);
            }).ToArray();

            await CreateReleaseAsync();
            if (Release is null) return;
            foreach (var (runtime, archive, installer) in packages)
            {
                await Release.UploadAsync(archive);
                PublishInstaller(runtime, installer);
            }
            await Release.UploadAsync(apk);
            await PublishReleaseAsync();
        });

    async Task PublishReleaseAsync()
    {
        if (Release is null)
            return;
        using var protocol = OpenReleaseProtocol();
        await Release.PublishAsync(GitTasks.GitCurrentCommit(), protocol, ReadPolicy(protocol), ReleaseSequence);
    }

    static string Required(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value
        ? value : throw new InvalidOperationException($"Missing release setting {name}.");

    static long ReleaseSequence => long.Parse(Required("KITOPIA_RELEASE_SEQUENCE"), CultureInfo.InvariantCulture);

    static ArtifactProtocol OpenReleaseProtocol()
    {
        if (!MLDsa.IsSupported) throw new PlatformNotSupportedException("The release runner needs native ML-DSA support.");
        var rootPath = Required("KITOPIA_RELEASE_ROOT");
        if (!Path.IsPathFullyQualified(rootPath)) throw new InvalidOperationException("Use an absolute KITOPIA_RELEASE_ROOT path.");
        return new ArtifactProtocol(File.ReadAllBytes(rootPath));
    }

    static TrustPolicy ReadPolicy(ArtifactProtocol protocol) => protocol.VerifyPolicy(JsonSerializer.Deserialize<SignedEnvelope>(
        File.ReadAllBytes(Required("KITOPIA_RELEASE_POLICY")), ArtifactProtocol.Json) ?? throw new JsonException());

    internal static SignedEnvelope SignInstaller(string version, bool prerelease, string notes, string rid,
        long length, string sha256)
    {
        using var protocol = OpenReleaseProtocol();
        var policy = ReadPolicy(protocol);
        using var key = MLDsa.ImportEncryptedPkcs8PrivateKey(Required("KITOPIA_SIGNER_PASSWORD"),
            File.ReadAllBytes(Required("KITOPIA_CLIENT_KEY")));
        var manifest = new ArtifactManifest(Guid.NewGuid(), "client", version, 1, rid,
            $"Kitopia{version}_{rid}_Installer.exe", length, sha256, DateTimeOffset.UtcNow)
        {
            Product = "kitopia", PackageType = "installer", Channel = prerelease ? "prerelease" : "stable",
            Sequence = ReleaseSequence,
            ReleaseNotes = notes
        };
        var signed = ArtifactProtocol.SignArtifact(manifest, File.ReadAllBytes(Required("KITOPIA_CLIENT_CERT")), key);
        protocol.Verify(signed, "client", policy);
        return signed;
    }

    static readonly Regex NoiseCommitPattern = new(
        @"^((chore|ci|tests?|docs|style|build|revert)(\([^)]*\))?!?\s*:|Revert\s+(""|'|:)|Merge\s+(branch|pull request|remote-tracking branch|commit|tag)\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    internal static string ResolveLocalReleaseNotes(string rootDirectory, NuGetVersion currentVersion)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory) || currentVersion is null)
            return null;

        var path = Path.Combine(rootDirectory, "release-notes", $"{currentVersion.ToNormalizedString()}.md");
        if (!File.Exists(path))
            return null;

        var content = File.ReadAllText(path, Encoding.UTF8)
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Trim();
        return content.Length > 0 ? content : null;
    }

    static async Task<string> BuildReleaseNotesAsync(GitHubClient client, IReadOnlyList<RepositoryTag> tags,
        NuGetVersion currentVersion, string currentCommit)
    {
        if (ResolveLocalReleaseNotes(RootDirectory, currentVersion) is { } localNotes)
            return localNotes;

        const string owner = GitHubDraftRelease.Owner;
        const string name = GitHubDraftRelease.Repository;
        if (tags.Count == 0)
            return "无明确更新说明";

        var previousTag = SelectPreviousReleaseTag(tags, currentVersion);
        var commits = previousTag?.Commit?.Sha is { Length: > 0 } previousCommit
            ? (await client.Repository.Commit.Compare(owner, name, previousCommit, currentCommit)).Commits.Reverse()
            : await client.Repository.Commit.GetAll(
                owner,
                name,
                new CommitRequest { Sha = currentCommit },
                new ApiOptions { PageSize = 100, PageCount = 1 });

        return FormatReleaseNotes(commits);
    }

    internal static RepositoryTag SelectPreviousReleaseTag(
        IEnumerable<RepositoryTag> tags,
        NuGetVersion currentVersion)
    {
        RepositoryTag bestTag = null;
        NuGetVersion bestVersion = null;

        foreach (var tag in tags)
        {
            if (string.IsNullOrWhiteSpace(tag?.Name) ||
                !NuGetVersion.TryParse(tag.Name.TrimStart('v', 'V'), out var tagVersion))
                continue;

            // Formal releases aggregate changes since the last stable release rather than intermediate prereleases.
            if (!currentVersion.IsPrerelease && tagVersion.IsPrerelease)
                continue;

            if (VersionComparer.VersionRelease.Compare(tagVersion, currentVersion) >= 0)
                continue;

            if (bestVersion is null || VersionComparer.VersionRelease.Compare(tagVersion, bestVersion) > 0)
            {
                bestVersion = tagVersion;
                bestTag = tag;
            }
        }

        return bestTag;
    }

    internal static string FormatReleaseNotes(IEnumerable<GitHubCommit> commits)
    {
        var body = new StringBuilder();
        foreach (var commit in commits)
        {
            var raw = commit?.Commit?.Message;
            if (string.IsNullOrWhiteSpace(raw) || raw.StartsWith('*'))
                continue;

            var subject = raw.Split(['\r', '\n'], 2, StringSplitOptions.RemoveEmptyEntries)[0].Trim();
            if (subject.Length < 3 || subject.StartsWith('*') || NoiseCommitPattern.IsMatch(subject))
                continue;

            body.Append("- ").AppendLine(subject);
        }

        return body.Length == 0 ? "无明确更新说明" : body.ToString().TrimEnd();
    }
}
