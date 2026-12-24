#pragma warning disable SYSLIB5006
using System.IO.Compression;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Kitopia.Feature.Downloads;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ApiException = Octokit.ApiException;
using static OfflineGitHub;

[TestClass]
public sealed class GitHubDraftReleaseTests
{
    [TestMethod]
    public async Task Create_ExistingTagReleaseOrDraft_NeverOverwrites()
    {
        using var github = new OfflineGitHub { TagExists = true };
        Assert.IsNull(await github.CreateAsync());
        github.TagExists = false;
        await github.CreateAsync();
        var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => github.CreateAsync());
        StringAssert.Contains(error.Message, "discard only that draft");
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => github.CreateAsync(commit: new string('a', 40)));
        github.Release!["draft"] = false;
        Assert.IsNull(await github.CreateAsync());
        Assert.AreEqual(1, github.CreateCount);
        Assert.AreEqual(0, github.PublishCount);
    }

    [TestMethod]
    public async Task Upload_StarterAsset_BlocksRetryUntilFailedDraftDiscarded()
    {
        using var github = new OfflineGitHub { IncompleteUpload = true };
        var release = await github.CreateAsync();
        var file = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(file, [1]);
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => release.UploadAsync(file));
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => github.CreateAsync());
            Assert.IsTrue(github.Release!["draft"]!.GetValue<bool>());
            Assert.AreEqual(0, github.PublishCount);
            github.Release = null;
            github.Assets.Clear();
            Assert.IsNotNull(await github.CreateAsync());
            Assert.AreEqual(2, github.CreateCount);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [TestMethod]
    [DataRow(true, true)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    public void UniversalApk_RequiresBothNativeAotLibraries(bool arm64, bool x64)
    {
        var path = Path.GetTempFileName();
        try
        {
            using (var apk = ZipFile.Open(path, ZipArchiveMode.Update))
            {
                foreach (var (abi, included) in new[] { ("arm64-v8a", arm64), ("x86_64", x64) })
                {
                    apk.CreateEntry($"lib/{abi}/libSkiaSharp.so");
                    if (!included) continue;
                    using var library = apk.CreateEntry($"lib/{abi}/libKitopia.Mobile.Android.so").Open();
                    library.WriteByte(1);
                }
            }
            if (arm64 && x64)
                Build.ValidateUniversalApk(path);
            else
                Assert.ThrowsExactly<InvalidDataException>(() => Build.ValidateUniversalApk(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    [DataRow("success")]
    [DataRow("missing-apk")]
    [DataRow("extra-split-apk")]
    [DataRow("stable")]
    [DataRow("missing-legacy")]
    [DataRow("wrong-legacy")]
    [DataRow("missing-arm64-manifest")]
    [DataRow("wrong-signed-hash")]
    [DataRow("invalid-signature")]
    [DataRow("remote-missing")]
    [DataRow("remote-extra")]
    [DataRow("remote-duplicate")]
    [DataRow("remote-size")]
    [DataRow("remote-id")]
    [DataRow("remote-state")]
    [DataRow("remote-digest")]
    [DataRow("remote-no-digest")]
    [DataRow("tag-race")]
    [DataRow("draft-changed")]
    [DataRow("head-changed")]
    [DataRow("publish-rejected")]
    [DataRow("tag-mismatch-after-publish")]
    [DataRow("different-sequence")]
    [DataRow("wrong-channel")]
    [DataRow("invalidated-policy")]
    public async Task Publish_OnlyCompleteVerifiedBuild_CreatesTagOnce(string scenario)
    {
        if (!MLDsa.IsSupported) Assert.Inconclusive("This test needs native ML-DSA.");
        using var github = new OfflineGitHub();
        var prerelease = scenario != "stable";
        var version = prerelease ? OfflineGitHub.Version : "1.7.3";
        var release = await github.CreateAsync(version);
        Assert.AreEqual(prerelease, release.Draft.Prerelease);
        using var rootKey = MLDsa.GenerateKey(System.Security.Cryptography.MLDsaAlgorithm.MLDsa87);
        using var signer = MLDsa.GenerateKey(System.Security.Cryptography.MLDsaAlgorithm.MLDsa65);
        var now = DateTimeOffset.UtcNow;
        var rootRequest = new CertificateRequest("CN=Offline Test Root", rootKey);
        rootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        rootRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        using var root = rootRequest.CreateSelfSigned(now.AddHours(-1), now.AddHours(1));
        var leafRequest = new CertificateRequest("CN=Offline Test Signer", signer);
        leafRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        leafRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        leafRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new(ArtifactProtocol.Purpose("client")) }, true));
        using var leaf = leafRequest.Create(root.SubjectName, X509SignatureGenerator.CreateForMLDsa(rootKey),
            now.AddMinutes(-5), now.AddMinutes(30), [1, 2, 3, 4]);
        using var protocol = new ArtifactProtocol(root.RawData);
        var policy = protocol.VerifyPolicy(ArtifactProtocol.SignPolicy(
            new TrustPolicy(1, now.AddMinutes(-1), now.AddHours(1), [], [], 1), root.RawData, rootKey));
        var temp = Directory.CreateTempSubdirectory("KitopiaDraft-");
        try
        {
            async Task Upload(string name, byte[] bytes)
            {
                var path = Path.Combine(temp.FullName, name);
                await File.WriteAllBytesAsync(path, bytes);
                await release.UploadAsync(path);
            }

            if (scenario != "missing-apk")
                await Upload("Kitopia.Mobile_android-universal.apk", [3, 4]);
            if (scenario == "extra-split-apk")
                await Upload("Kitopia.Mobile_android-x64.apk", [3, 4]);
            foreach (var arch in new[] { "x64", "arm64" })
            {
                var rid = "win-" + arch;
                var name = $"Kitopia{version}_{rid}_Installer.exe";
                var bytes = Encoding.UTF8.GetBytes(rid);
                await Upload($"Kitopia{version}_{rid}.zip", [1, 2]);
                await Upload(name, bytes);
                if (arch == "x64" && scenario != "missing-legacy")
                    await Upload($"Kitopia{version}_Installer.exe", scenario == "wrong-legacy" ? [5] : bytes);
                if (arch == "arm64" && scenario == "missing-arm64-manifest")
                    continue;
                var sha = scenario == "wrong-signed-hash" ? new string('0', 64) : Convert.ToHexStringLower(SHA256.HashData(bytes));
                var manifest = new ArtifactManifest(Guid.NewGuid(), "client", version, 1, rid, name, bytes.Length, sha, now)
                {
                    Product = "kitopia", PackageType = "installer", Channel = prerelease && scenario != "wrong-channel" ? "prerelease" : "stable",
                    Sequence = scenario == "different-sequence" ? 3 : 2, ReleaseNotes = Notes
                };
                var envelope = ArtifactProtocol.SignArtifact(manifest, leaf.RawData, signer);
                if (scenario == "invalid-signature") envelope.Signature[0] ^= 1;
                await Upload(name + ".manifest.json", JsonSerializer.SerializeToUtf8Bytes(envelope, ArtifactProtocol.Json));
            }
            Assert.AreEqual(0, github.PublishCount);
            Assert.IsFalse(github.TagExists);
            var assets = github.Assets;
            switch (scenario)
            {
                case "remote-missing": assets.RemoveAt(0); break;
                case "remote-extra": assets.Add(new() { ["name"] = "unknown" }); break;
                case "remote-duplicate": assets[1] = assets[0]; break;
                case "remote-size": assets[0]["size"] = 7; break;
                case "remote-id": assets[0]["id"] = 77; break;
                case "remote-state": assets[0]["state"] = "starter"; break;
                case "remote-digest": assets[0]["digest"] = "sha256:" + new string('0', 64); break;
                case "remote-no-digest": assets[0].Remove("digest"); break;
                case "tag-race": github.TagExists = true; break;
                case "draft-changed": github.Release!["target_commitish"] = new string('a', 40); break;
                case "publish-rejected": github.FailPublication = true; break;
                case "tag-mismatch-after-publish": github.TagCommit = new string('c', 40); break;
                case "invalidated-policy": policy = policy with { MinimumClientSequence = 3 }; break;
            }
            Task Publish() => release.PublishAsync(scenario == "head-changed" ? new string('a', 40) : Commit, protocol, policy, 2);
            switch (scenario)
            {
                case "success" or "stable":
                    await Publish();
                    Assert.AreEqual(1, github.PublishCount);
                    Assert.IsTrue(github.TagExists);
                    Assert.IsFalse(github.Release!["draft"]!.GetValue<bool>());
                    Assert.IsNull(await github.CreateAsync(version));
                    Assert.AreEqual(1, github.CreateCount);
                    return;
                case "tag-race" or "draft-changed" or "head-changed":
                    await Assert.ThrowsExactlyAsync<InvalidOperationException>(Publish);
                    break;
                case "tag-mismatch-after-publish":
                    await Assert.ThrowsExactlyAsync<InvalidOperationException>(Publish);
                    Assert.AreEqual(1, github.PublishCount);
                    Assert.IsNull(await github.CreateAsync(version));
                    return;
                case "invalid-signature" or "invalidated-policy":
                    await Assert.ThrowsExactlyAsync<CryptographicException>(Publish);
                    break;
                case "publish-rejected":
                    await Assert.ThrowsAsync<ApiException>(Publish);
                    break;
                default:
                    await Assert.ThrowsExactlyAsync<InvalidDataException>(Publish);
                    break;
            }
            Assert.AreEqual(scenario == "publish-rejected" ? 1 : 0, github.PublishCount);
            Assert.IsTrue(github.Release!["draft"]!.GetValue<bool>());
        }
        finally
        {
            temp.Delete(true);
        }
    }

    [TestMethod]
    public void ResolveLocalReleaseNotes_PrefersMatchingNormalizedVersionFile()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var version = NuGet.Versioning.NuGetVersion.Parse("1.8.1-rc.1");
            Assert.IsNull(Build.ResolveLocalReleaseNotes(temp.FullName, version));

            var notesDir = Directory.CreateDirectory(Path.Combine(temp.FullName, "release-notes"));
            var notesPath = Path.Combine(notesDir.FullName, "1.8.1-rc.1.md");
            File.WriteAllText(notesPath, "   \r\n  ");
            Assert.IsNull(Build.ResolveLocalReleaseNotes(temp.FullName, version));

            File.WriteAllText(notesPath, "  ## Kitopia 1.8.1-rc.1\n- Added feature X  \n");
            Assert.AreEqual("## Kitopia 1.8.1-rc.1\n- Added feature X",
                Build.ResolveLocalReleaseNotes(temp.FullName, version));
        }
        finally
        {
            temp.Delete(true);
        }
    }

    [TestMethod]
    public void FormatReleaseNotes_FiltersInternalNoiseAndUsesFirstLineBullets()
    {
        static Octokit.GitHubCommit Commit(string message) =>
            new Octokit.Internal.SimpleJsonSerializer().Deserialize<Octokit.GitHubCommit>(
                System.Text.Json.JsonSerializer.Serialize(new { commit = new { message } }));

        var notes = Build.FormatReleaseNotes([
            Commit("*chore: bump version to 1.8.1"),
            Commit("chore: tidy scripts"),
            Commit("ci: cache workload"),
            Commit("test: isolate headless runner"),
            Commit("docs(readme): tweak badge"),
            Commit("style: format files"),
            Commit("build(deps): bump package"),
            Commit("Revert \"something\""),
            Commit("Merge branch 'main'"),
            Commit("Merge settings panels"),
            Commit("feat(search): show file actions\n\nLong implementation body"),
            Commit("fix: keep settings scrollbar below tabs")
        ]);

        Assert.AreEqual(
            "- Merge settings panels" + Environment.NewLine +
            "- feat(search): show file actions" + Environment.NewLine +
            "- fix: keep settings scrollbar below tabs",
            notes);
        Assert.AreEqual("无明确更新说明", Build.FormatReleaseNotes([Commit("chore: only internal")]));
    }
}
