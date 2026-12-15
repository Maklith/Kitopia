#pragma warning disable SYSLIB5006
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Kitopia.Desktop.Features.Services.Downloads;
using Kitopia.Feature.Downloads;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace KitopiaTest.Services;

[TestClass]
public sealed class ArtifactProtocolTests
{
    [TestMethod]
    public void DesktopDownloads_BuiltAssembly_InitializesManagerWithPinnedRoot()
    {
        Assert.IsNotNull(DesktopDownloads.Manager);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Verify_SignedArtifactAndTrustPolicy_RejectsTamperingAndWrongPurpose(bool managed)
    {
        if (!MLDsa.IsSupported) Assert.Inconclusive("The native .NET ML-DSA provider is unavailable on this test host.");
        using var rootKey = MLDsa.GenerateKey(System.Security.Cryptography.MLDsaAlgorithm.MLDsa87);
        using var leafKey = MLDsa.GenerateKey(System.Security.Cryptography.MLDsaAlgorithm.MLDsa65);
        var now = DateTimeOffset.UtcNow;
        var rootRequest = new CertificateRequest("CN=Kitopia protocol test root", rootKey);
        rootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        rootRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        using var root = rootRequest.CreateSelfSigned(now.AddMinutes(-2), now.AddHours(1));
        var leafRequest = new CertificateRequest("CN=Kitopia protocol test plugin signer", leafKey);
        leafRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        leafRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        var purpose = new OidCollection { new(ArtifactProtocol.Purpose("plugin")) };
        leafRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(purpose, true));
        using var leaf = leafRequest.Create(root.SubjectName, X509SignatureGenerator.CreateForMLDsa(rootKey),
            now.AddMinutes(-1), now.AddMinutes(30), [1, 2, 3, 4]);
        using var protocol = new ArtifactProtocol(root.RawData, managed);

        var policy = new TrustPolicy(1, now.AddMinutes(-1), now.AddHours(1), [], [], 1);
        var signedPolicy = ArtifactProtocol.SignPolicy(policy, root.RawData, rootKey);
        var acceptedPolicy = protocol.VerifyPolicy(signedPolicy);
        var manifest = new ArtifactManifest(Guid.NewGuid(), "plugin", "1.2.3", 1, "win-x64",
            "sample_1.2.3_win-x64.zip", 3, Convert.ToHexStringLower(SHA256.HashData([0, 1, 2])), now)
        {
            NameSign = "sample",
            PluginId = 7
        };
        var envelope = ArtifactProtocol.SignArtifact(manifest, leaf.RawData, leafKey);

        Assert.AreEqual(manifest, protocol.Verify(envelope, "plugin", acceptedPolicy));
        var changed = envelope.Signature.ToArray();
        changed[8] ^= 1;
        Assert.ThrowsExactly<CryptographicException>(() => protocol.Verify(envelope with { Signature = changed }, "plugin", acceptedPolicy));
        Assert.ThrowsExactly<CryptographicException>(() => protocol.Verify(envelope, "scenario", acceptedPolicy));
        Assert.ThrowsExactly<CryptographicException>(() => protocol.VerifyPolicy(signedPolicy with
        {
            Payload = [.. signedPolicy.Payload, 0]
        }));
        Assert.ThrowsExactly<CryptographicException>(() => protocol.Verify(envelope with
        {
            Signature = [.. envelope.Signature, 0]
        }, "plugin", acceptedPolicy));
        Assert.ThrowsExactly<CryptographicException>(() => protocol.Verify(envelope,
            "plugin", acceptedPolicy with { RevokedArtifacts = [manifest.ArtifactId] }));
    }
}
