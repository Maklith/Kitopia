#pragma warning disable SYSLIB5006
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Kitopia.Desktop.Features.Services.Downloads;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Feature.Downloads;

namespace KitopiaTest.Services;

internal sealed class DownloadFixture : IDisposable
{
    private readonly MLDsa _ca;
    private readonly MLDsa _signer;
    private readonly X509Certificate2 _root;
    private readonly DirectoryInfo _directory;
    public DownloadManager Manager { get; }
    public TrustPolicy Policy { get; set; } = new(1, DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1), [], [], 1);

    public DownloadFixture(IAccountService? account = null)
    {
        if (!MLDsa.IsSupported) Assert.Inconclusive("Native ML-DSA unavailable");
        _ca = MLDsa.GenerateKey(System.Security.Cryptography.MLDsaAlgorithm.MLDsa87);
        _signer = MLDsa.GenerateKey(System.Security.Cryptography.MLDsaAlgorithm.MLDsa65);
        var request = new CertificateRequest("CN=Kitopia Test Root", _ca);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        _root = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(2));
        _directory = Directory.CreateTempSubdirectory("KitopiaTrust-");
        Manager = new DownloadManager(_root.RawData, Path.Combine(_directory.FullName, "policy"), account);
    }

    public SignedEnvelope Sign(ArtifactManifest manifest)
    {
        var request = new CertificateRequest("CN=Kitopia Test Signer", _signer);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new(ArtifactProtocol.Purpose(manifest.Kind)) }, true));
        using var leaf = request.Create(_root.SubjectName, X509SignatureGenerator.CreateForMLDsa(_ca),
            DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1), RandomNumberGenerator.GetBytes(16));
        return ArtifactProtocol.SignArtifact(manifest, leaf.RawData, _signer);
    }

    public HttpResponseMessage ManifestResponse(ArtifactManifest manifest) =>
        new() { Content = JsonContent.Create(new { flag = true, data = Sign(manifest) }) };
    public HttpResponseMessage TrustResponse() =>
        new() { Content = JsonContent.Create(new { flag = true, data = ArtifactProtocol.SignPolicy(Policy, _root.RawData, _ca) }) };

    public void Dispose()
    {
        Manager.Dispose();
        _root.Dispose();
        _ca.Dispose();
        _signer.Dispose();
        _directory.Delete(true);
    }
}
