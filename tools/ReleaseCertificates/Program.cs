#pragma warning disable SYSLIB5006
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Kitopia.Feature.Downloads;

if (!MLDsa.IsSupported)
    throw new PlatformNotSupportedException("The .NET native ML-DSA provider is unavailable; signing is disabled.");

try
{
    switch (args)
    {
        case ["initialize", _, _]:
        case ["renew", _, _]:
        case ["renew", _, _, "--recover-expired"]:
            if (!Console.IsInputRedirected || !int.TryParse(args[2], out var days) || days is < 1 or > 366)
                throw new ArgumentException("Use ReleaseCertificates.ps1 with a validity of 1 to 366 days.");
            Console.InputEncoding = new UTF8Encoding(false, true);
            var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(args[1]));
            if (args[0] == "initialize") Initialize(directory, days);
            else Renew(directory, days, args.Length == 4);
            break;
        case ["root", var prefix]:
            Issue(prefix, "root", Password("KITOPIA_ROOT_PASSWORD"));
            break;
        case ["issue", var rootPrefix, var kind, var leafPrefix]:
            _ = ArtifactProtocol.Purpose(kind);
            Issue(leafPrefix, kind, Password("KITOPIA_SIGNER_PASSWORD"), rootPrefix, Password("KITOPIA_ROOT_PASSWORD"));
            break;
        case ["policy", var issuer, var input, var output]:
            var policy = JsonSerializer.Deserialize<TrustPolicy>(File.ReadAllBytes(input), ArtifactProtocol.Json)
                         ?? throw new JsonException("Empty trust policy.");
            WriteNew(output, SignPolicy(issuer, Password("KITOPIA_ROOT_PASSWORD"), policy));
            break;
        default:
            throw new ArgumentException("Use ReleaseCertificates.ps1 or root <prefix> | issue <rootPrefix> <client|plugin|scenario|log> <prefix> | policy <rootPrefix> <policy.json> <output.json>");
    }
}
catch (Exception error)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}
return 0;

static void Initialize(string directory, int days)
{
    if (Path.Exists(directory)) throw new IOException("Initialization requires a new directory.");
    var kinds = new[] { "root", "client", "plugin", "scenario", "log" };
    var passwords = kinds.Select(_ => Password()).ToArray();
    if (passwords.Distinct(StringComparer.Ordinal).Count() != kinds.Length || Console.ReadLine() != null)
        throw new ArgumentException("Use five distinct passwords, each on one line.");

    var staging = directory + "." + Guid.NewGuid().ToString("N") + ".tmp";
    if (OperatingSystem.IsWindows()) Directory.CreateDirectory(staging);
    else Directory.CreateDirectory(staging, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    try
    {
        var rootPrefix = Path.Combine(staging, "root");
        Issue(rootPrefix, "root", passwords[0]);
        for (var i = 1; i < kinds.Length; i++)
            Issue(Path.Combine(staging, kinds[i]), kinds[i], passwords[i], rootPrefix, passwords[0]);
        var now = DateTimeOffset.UtcNow;
        var policy = new TrustPolicy(1, now, now.AddDays(days), [], [], 0);
        WriteNew(Path.Combine(staging, "policy.signed.json"), SignPolicy(rootPrefix, passwords[0], policy));
        Directory.Move(staging, directory);
        Console.WriteLine($"Initialized policy v1, expires {policy.ExpiresAt:O}");
    }
    finally
    {
        if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
    }
}

static void Renew(string directory, int days, bool recoverExpired)
{
    var password = Password();
    var rootPrefix = Path.Combine(directory, "root");
    var path = Path.Combine(directory, "policy.signed.json");
    var temporary = path + ".tmp";
    // Reserve the sibling before reading, so concurrent renewals cannot sign the same version.
    var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
    TrustPolicy next;
    try
    {
        byte[] original;
        using (output)
        {
            original = File.ReadAllBytes(path);
            var signed = JsonSerializer.Deserialize<SignedEnvelope>(original, ArtifactProtocol.Json)
                         ?? throw new JsonException("Empty signed policy.");
            var root = File.ReadAllBytes(rootPrefix + ".der");
            using var verifier = new ArtifactProtocol(root);
            var previous = recoverExpired ? verifier.VerifyPolicyForRenewal(signed) : verifier.VerifyPolicy(signed);
            var now = DateTimeOffset.UtcNow;
            if (recoverExpired && previous.ExpiresAt > now)
                throw new ArgumentException("Use -RecoverExpired only after the policy expires.");
            next = previous with { Version = checked(previous.Version + 1), IssuedAt = now, ExpiresAt = now.AddDays(days) };
            output.Write(SignPolicy(rootPrefix, password, next, root));
            output.Flush(flushToDisk: true);
        }
        if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(original))
            throw new IOException("The policy changed during renewal.");
        File.Replace(temporary, path, null);
    }
    catch
    {
        File.Delete(temporary);
        throw;
    }
    Console.WriteLine($"Renewed policy v{next.Version}, expires {next.ExpiresAt:O}");
}

static byte[] SignPolicy(string prefix, string password, TrustPolicy policy, byte[]? root = null)
{
    root ??= File.ReadAllBytes(prefix + ".der");
    using var key = MLDsa.ImportEncryptedPkcs8PrivateKey(password, File.ReadAllBytes(prefix + ".p8"));
    var signed = ArtifactProtocol.SignPolicy(policy, root, key);
    using var verifier = new ArtifactProtocol(root);
    verifier.VerifyPolicy(signed);
    return JsonSerializer.SerializeToUtf8Bytes(signed, ArtifactProtocol.Json);
}

static void Issue(string prefix, string kind, string password, string? rootPrefix = null, string? rootPassword = null)
{
    if (password == rootPassword) throw new ArgumentException("Use a signer password distinct from the root password.");
    if (Path.Exists(prefix + ".der") || Path.Exists(prefix + ".p8"))
        throw new IOException("Certificate or private key already exists. Choose a new prefix.");
    var root = kind == "root";
    var algorithm = root ? MLDsaAlgorithm.MLDsa87 : MLDsaAlgorithm.MLDsa65;
    using var key = MLDsa.GenerateKey(algorithm);
    var now = DateTimeOffset.UtcNow;
    var request = new CertificateRequest(root ? "CN=Kitopia Root CA" : $"CN=Kitopia {kind} Release Signing", key);
    request.CertificateExtensions.Add(new X509BasicConstraintsExtension(root, root, 0, true));
    request.CertificateExtensions.Add(new X509KeyUsageExtension(
        root ? X509KeyUsageFlags.KeyCertSign : X509KeyUsageFlags.DigitalSignature, true));
    X509Certificate2 certificate;
    if (root)
    {
        certificate = request.CreateSelfSigned(now.AddMinutes(-5), now.AddYears(15));
    }
    else
    {
        ArgumentNullException.ThrowIfNull(rootPrefix);
        ArgumentNullException.ThrowIfNull(rootPassword);
        var purposes = new OidCollection { new(ArtifactProtocol.Purpose(kind)) };
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(purposes, true));
        using var rootCertificate = X509CertificateLoader.LoadCertificateFromFile(rootPrefix + ".der");
        using var rootKey = MLDsa.ImportEncryptedPkcs8PrivateKey(rootPassword, File.ReadAllBytes(rootPrefix + ".p8"));
        var before = rootCertificate.NotBefore > now.AddMinutes(-5) ? rootCertificate.NotBefore : now.AddMinutes(-5);
        var after = rootCertificate.NotAfter < now.AddYears(kind == "client" ? 2 : 1)
            ? rootCertificate.NotAfter : now.AddYears(kind == "client" ? 2 : 1);
        certificate = request.Create(rootCertificate.SubjectName,
            X509SignatureGenerator.CreateForMLDsa(rootKey), before, after, CreateSerial());
        using var trust = new ArtifactProtocol(rootCertificate.RawData);
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(rootCertificate);
        chain.ChainPolicy.DisableCertificateDownloads = true;
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        if (!chain.Build(certificate)) throw new CryptographicException("Issued release certificate did not chain to the configured root.");
    }

    using var issued = certificate;
    var publicBytes = certificate.Export(X509ContentType.Cert);
    var pbe = new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 600_000);
    var encryptedKey = key.ExportEncryptedPkcs8PrivateKey(password, pbe);
    WriteNew(prefix + ".der", publicBytes);
    WriteNew(prefix + ".p8", encryptedKey);
    Console.WriteLine(ArtifactProtocol.Fingerprint(publicBytes));
}

static byte[] CreateSerial()
{
    var serial = RandomNumberGenerator.GetBytes(16);
    serial[0] &= 0x7f;
    if (serial.All(value => value == 0)) serial[^1] = 1;
    return serial;
}

static string Password(string? name = null)
{
    var value = name == null ? Console.ReadLine() : Environment.GetEnvironmentVariable(name);
    if (value is { Length: >= 16 } && !string.IsNullOrWhiteSpace(value)) return value;
    throw new InvalidOperationException($"{name ?? "Password"} must have at least 16 characters.");
}

static void WriteNew(string path, byte[] bytes)
{
    using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        output.Write(bytes);
    if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
}
