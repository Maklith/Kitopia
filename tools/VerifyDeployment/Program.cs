#pragma warning disable SYSLIB5006
using System.Security.Cryptography;
using Kitopia.Feature.Downloads;

try
{
    if (args is not [var rootPath, var api, var legacy])
        throw new ArgumentException("Usage: VerifyDeployment <root.der> <api-https-origin> <legacy-https-origin>");
    if (!MLDsa.IsSupported)
        throw new PlatformNotSupportedException("Native .NET 10 ML-DSA support is required.");

    var root = await File.ReadAllBytesAsync(rootPath);
    using var protocol = new ArtifactProtocol(root);
    Console.WriteLine($"Root SHA256 {ArtifactProtocol.Fingerprint(root)}");
    using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
    using var timeout = new CancellationTokenSource(TimeSpan.FromHours(1));
    await new DeploymentVerifier(client, protocol).VerifyAsync(api, legacy, timeout.Token);
    Console.WriteLine("PASS  Stable Windows deployment and legacy compatibility verified.");
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine($"FAIL  {error.Message}");
    return 1;
}
