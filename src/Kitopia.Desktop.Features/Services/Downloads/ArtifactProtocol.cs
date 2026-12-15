#nullable enable
#pragma warning disable SYSLIB5006 // .NET 10 ML-DSA provider
using System;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kitopia.Feature.Downloads;

public sealed record SignedEnvelope(string Format, string Algorithm, string CertificateId, byte[] Payload,
    byte[] Signature, byte[] Certificate);

public sealed record ArtifactManifest(Guid ArtifactId, string Kind, string Version, long Revision,
    string RuntimeIdentifier, string FileName, long FileSize, string Sha256, DateTimeOffset PublishedAt)
{
    public int SchemaVersion { get; init; } = 1;
    public string HashAlgorithm { get; init; } = "SHA256";
    public string Publication { get; init; } = "published";
    public string? Product { get; init; }
    public string? Channel { get; init; }
    public string? PackageType { get; init; }
    public long Sequence { get; init; }
    public string? ReleaseNotes { get; init; }
    public string? NameSign { get; init; }
    public long? PluginId { get; init; }
    public long? ScenarioId { get; init; }
    public string? SourceUuid { get; init; }
    public long? AuthorId { get; init; }
}

public sealed record TrustPolicy(long Version, DateTimeOffset IssuedAt, DateTimeOffset ExpiresAt,
    string[] RevokedCertificates, Guid[] RevokedArtifacts, long MinimumClientSequence);

/// <summary>Kitopia ML-DSA trust and signature validation with a pinned two-certificate chain.</summary>
public sealed class ArtifactProtocol : IDisposable
{
    private const string ArtifactFormat = "kitopia-artifact-v1";
    private const string TrustFormat = "kitopia-trust-v1";
    private const string Mldsa65Oid = "2.16.840.1.101.3.4.3.18";
    private const string Mldsa87Oid = "2.16.840.1.101.3.4.3.19";
    private readonly X509Certificate2 _root;
    private readonly string _rootId;
#if KITOPIA_MANAGED_VERIFY
    private readonly bool _managed = !MLDsa.IsSupported;
    internal ArtifactProtocol(byte[] root, bool managed) : this(root) => _managed = managed;
#endif

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public ArtifactProtocol(byte[] pinnedRootCertificate)
    {
        ArgumentNullException.ThrowIfNull(pinnedRootCertificate);
        _root = X509CertificateLoader.LoadCertificate(pinnedRootCertificate);
        Require(pinnedRootCertificate.AsSpan().SequenceEqual(_root.RawData));
        Require(_root.PublicKey.Oid.Value == Mldsa87Oid && _root.SignatureAlgorithm.Value == Mldsa87Oid &&
                _root.Extensions.Count == 2 && CriticalExtensionsAre(_root.Extensions, "2.5.29.15", "2.5.29.19"));
        Require(_root.Extensions.OfType<X509BasicConstraintsExtension>().SingleOrDefault() is
            { CertificateAuthority: true, HasPathLengthConstraint: true, PathLengthConstraint: 0 });
        Require(_root.Extensions.OfType<X509KeyUsageExtension>().SingleOrDefault() is
            { KeyUsages: X509KeyUsageFlags.KeyCertSign });
        _rootId = Fingerprint(_root.RawData);
    }

    public static string Fingerprint(byte[] derCertificate) => Convert.ToHexStringLower(SHA256.HashData(derCertificate));

    public static string Purpose(string kind) => kind switch
    {
        "client" => "2.25.145544679456784246176215965455015736195.1",
        "plugin" => "2.25.145544679456784246176215965455015736195.2",
        "scenario" => "2.25.145544679456784246176215965455015736195.3",
        "log" => "2.25.145544679456784246176215965455015736195.4",
        _ => throw new CryptographicException("Unknown artifact purpose.")
    };

    public static SignedEnvelope SignArtifact(ArtifactManifest manifest, byte[] certificate, MLDsa key)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        using var leaf = X509CertificateLoader.LoadCertificate(certificate);
        Require(leaf.PublicKey.Oid.Value == Mldsa65Oid && leaf.SignatureAlgorithm.Value == Mldsa87Oid);
        using var publicKey = leaf.GetMLDsaPublicKey() ?? throw new CryptographicException();
        Require(publicKey.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(key.ExportSubjectPublicKeyInfo()));
        return Sign(ArtifactFormat, "ML-DSA-65", JsonSerializer.SerializeToUtf8Bytes(manifest, Json),
            leaf.RawData, key);
    }

    public static SignedEnvelope SignPolicy(TrustPolicy policy, byte[] rootCertificate, MLDsa rootKey)
    {
        ArgumentNullException.ThrowIfNull(policy);
        using var root = X509CertificateLoader.LoadCertificate(rootCertificate);
        Require(root.PublicKey.Oid.Value == Mldsa87Oid && root.SignatureAlgorithm.Value == Mldsa87Oid);
        using var publicKey = root.GetMLDsaPublicKey() ?? throw new CryptographicException();
        Require(publicKey.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(rootKey.ExportSubjectPublicKeyInfo()));
        return Sign(TrustFormat, "ML-DSA-87", JsonSerializer.SerializeToUtf8Bytes(policy, Json), root.RawData, rootKey);
    }

    private static SignedEnvelope Sign(string format, string algorithm, byte[] payload, byte[] certificate, MLDsa key)
    {
        var signature = key.SignData(SigningBytes(format, payload), []);
        return new SignedEnvelope(format, algorithm, Fingerprint(certificate), payload, signature, certificate);
    }

    public TrustPolicy VerifyPolicy(SignedEnvelope envelope)
    {
        var policy = VerifyPolicyForRenewal(envelope);
        Require(DateTimeOffset.UtcNow < policy.ExpiresAt);
        return policy;
    }

    // Only for offline policy rotation and diagnostics. An expired policy cannot authorize artifacts.
    internal TrustPolicy VerifyPolicyForRenewal(SignedEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        Require(_root.NotBefore.ToUniversalTime() <= DateTime.UtcNow && _root.NotAfter.ToUniversalTime() >= DateTime.UtcNow &&
                envelope.CertificateId == _rootId && envelope.Certificate.AsSpan().SequenceEqual(_root.RawData));
        var policy = VerifyPayload<TrustPolicy>(envelope, _root, TrustFormat, "ML-DSA-87", 4627);
        var now = DateTimeOffset.UtcNow;
        Require(policy.Version > 0 && policy.MinimumClientSequence >= 0 && policy.IssuedAt <= now && policy.ExpiresAt > policy.IssuedAt &&
                policy.ExpiresAt - policy.IssuedAt <= TimeSpan.FromDays(366) &&
                policy.RevokedCertificates.All(id => id is { Length: 64 } && id.All(Uri.IsHexDigit)) &&
                policy.RevokedCertificates.Distinct(StringComparer.OrdinalIgnoreCase).Count() == policy.RevokedCertificates.Length &&
                policy.RevokedArtifacts.Distinct().Count() == policy.RevokedArtifacts.Length);
        return policy;
    }

    public ArtifactManifest Verify(SignedEnvelope envelope, string kind, TrustPolicy policy)
    {
        var manifest = VerifyLeaf<ArtifactManifest>(envelope, kind, policy, ArtifactFormat);
        ValidateManifest(manifest, kind, policy, DateTimeOffset.UtcNow);
        return manifest;
    }

    private T VerifyLeaf<T>(SignedEnvelope envelope, string kind, TrustPolicy policy, string format) where T : class
    {
        ArgumentNullException.ThrowIfNull(envelope);
        ArgumentNullException.ThrowIfNull(policy);
        var now = DateTimeOffset.UtcNow;
        Require(policy.IssuedAt <= now && policy.ExpiresAt > now &&
                !policy.RevokedCertificates.Contains(envelope.CertificateId, StringComparer.OrdinalIgnoreCase));
        using var leaf = X509CertificateLoader.LoadCertificate(envelope.Certificate);
        Require(envelope.Certificate.AsSpan().SequenceEqual(leaf.RawData) && leaf.PublicKey.Oid.Value == Mldsa65Oid &&
                leaf.SignatureAlgorithm.Value == Mldsa87Oid && leaf.Extensions.Count == 3 &&
                CriticalExtensionsAre(leaf.Extensions, "2.5.29.15", "2.5.29.19", "2.5.29.37") &&
                leaf.Extensions.OfType<X509BasicConstraintsExtension>().SingleOrDefault() is
                    { CertificateAuthority: false, HasPathLengthConstraint: false } &&
                leaf.Extensions.OfType<X509KeyUsageExtension>().SingleOrDefault() is
                    { KeyUsages: X509KeyUsageFlags.DigitalSignature });
        var eku = leaf.Extensions.OfType<X509EnhancedKeyUsageExtension>().SingleOrDefault();
        Require(eku is not null && eku.EnhancedKeyUsages.Count == 1 && eku.EnhancedKeyUsages[0].Value == Purpose(kind));
        Require(Fingerprint(leaf.RawData) == envelope.CertificateId);
        VerifyIssuer(leaf);
        return VerifyPayload<T>(envelope, leaf, format, "ML-DSA-65", 3309);
    }

    private static void ValidateManifest(ArtifactManifest manifest, string kind, TrustPolicy policy, DateTimeOffset now)
    {
        Require(manifest.SchemaVersion == 1 && manifest.HashAlgorithm == "SHA256" && manifest.Kind == kind &&
                manifest.ArtifactId != Guid.Empty && !policy.RevokedArtifacts.Contains(manifest.ArtifactId) &&
                manifest.Revision > 0 && manifest.FileSize > 0 && manifest.Sha256.Length == 64 &&
                manifest.Sha256.All(Uri.IsHexDigit) && !string.IsNullOrWhiteSpace(manifest.Version) &&
                manifest.PublishedAt <= now && manifest.Publication is "published" or "private" &&
                manifest.FileName.Length is > 0 and <= 255 &&
                !manifest.FileName.Any(c => char.IsControl(c) || c is '/' or '\\' or ':') &&
                manifest.FileName is not ("." or ".."));
        Require(kind switch
        {
            "client" => manifest.Product == "kitopia" && manifest.Publication == "published" &&
                        manifest.PackageType == "installer" && manifest.Channel is "stable" or "prerelease" &&
                        manifest.RuntimeIdentifier is "win-x64" or "win-arm64" && manifest.Sequence > 0 &&
                        manifest.Sequence >= policy.MinimumClientSequence,
            "plugin" => manifest.PluginId > 0 && !string.IsNullOrWhiteSpace(manifest.NameSign) &&
                        manifest.RuntimeIdentifier is "win-x64" or "win-arm64" or "linux-x64" or "linux-arm64" or "osx-x64" or "osx-arm64" or "any",
            "scenario" => manifest.ScenarioId > 0 && manifest.AuthorId > 0 &&
                          Guid.TryParse(manifest.SourceUuid, out _) && manifest.FileSize <= 2 * 1024 * 1024 &&
                          manifest.RuntimeIdentifier == "any",
            _ => false
        });
    }

    private void VerifyIssuer(X509Certificate2 leaf)
    {
#if KITOPIA_MANAGED_VERIFY
        if (_managed)
        {
            Require(leaf.IssuerName.RawData.AsSpan().SequenceEqual(_root.SubjectName.RawData));
            var parser = new Org.BouncyCastle.X509.X509CertificateParser();
            var root = parser.ReadCertificate(_root.RawData);
            var signer = parser.ReadCertificate(leaf.RawData);
            Require(root.IsValidNow && signer.IsValidNow && signer.IsSignatureValid(root.GetPublicKey()));
            return;
        }
#endif
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(_root);
        chain.ChainPolicy.DisableCertificateDownloads = true;
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        Require(chain.Build(leaf) && chain.ChainElements.Count == 2 &&
                Fingerprint(chain.ChainElements[1].Certificate.RawData) == _rootId);
    }

    private T VerifyPayload<T>(SignedEnvelope envelope, X509Certificate2 certificate,
        string expectedFormat, string expectedAlgorithm, int signatureLength) where T : class
    {
        Require(envelope.Format == expectedFormat && envelope.Algorithm == expectedAlgorithm &&
                envelope.CertificateId == Fingerprint(certificate.RawData) &&
                envelope.Payload is { Length: > 0 and <= 262144 } && envelope.Signature.Length == signatureLength);
        var bytes = SigningBytes(expectedFormat, envelope.Payload);
#if KITOPIA_MANAGED_VERIFY
        if (_managed)
        {
            var verifier = Org.BouncyCastle.Security.SignerUtilities.GetSigner(expectedAlgorithm);
            verifier.Init(false, new Org.BouncyCastle.X509.X509CertificateParser().ReadCertificate(certificate.RawData).GetPublicKey());
            verifier.BlockUpdate(bytes, 0, bytes.Length);
            Require(verifier.VerifySignature(envelope.Signature));
        }
        else
#endif
        {
            using var key = certificate.GetMLDsaPublicKey() ?? throw new CryptographicException();
            Require(key.VerifyData(bytes, envelope.Signature));
        }
        return JsonSerializer.Deserialize<T>(envelope.Payload, Json) ?? throw new JsonException("Empty signed payload.");
    }

    private static bool CriticalExtensionsAre(X509ExtensionCollection extensions, params string[] expected) =>
        extensions.Cast<X509Extension>().Where(extension => extension.Critical)
            .Select(extension => extension.Oid?.Value).Order(StringComparer.Ordinal)
            .SequenceEqual(expected.Order(StringComparer.Ordinal));

    private const string TreeFormat = "kitopia-tree-v1";
    public sealed record TreeHead(int Size, string RootHash, DateTimeOffset IssuedAt);

    public TreeHead VerifyTree(SignedEnvelope envelope, TrustPolicy policy)
    {
        var head = VerifyLeaf<TreeHead>(envelope, "log", policy, TreeFormat);
        Require(head.Size >= 0 && head.RootHash.Length == 64 && head.RootHash.All(Uri.IsHexDigit) &&
            head.IssuedAt != default && head.IssuedAt <= DateTimeOffset.UtcNow);
        return head;
    }

    private static byte[] SigningBytes(string format, byte[] payload)
    {
        Require(payload is { Length: > 0 and <= 262144 });
        ReadOnlySpan<byte> prefix = format switch
        {
            TrustFormat => "Kitopia.Trust.v1\n"u8,
            TreeFormat => "Kitopia.Tree.v1\n"u8,
            ArtifactFormat => "Kitopia.Artifact.v1\n"u8,
            _ => throw new CryptographicException()
        };
        var result = new byte[prefix.Length + payload.Length];
        prefix.CopyTo(result);
        payload.CopyTo(result, prefix.Length);
        return result;
    }

    private static void Require(bool valid)
    {
        if (!valid) throw new CryptographicException("Invalid Kitopia ML-DSA release certificate, policy or manifest.");
    }

    public void Dispose() => _root.Dispose();
}
