using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Xml.Linq;
using Fallout.Common;
using Fallout.Common.CI.GitHubActions;
using Fallout.Common.IO;
using Fallout.Common.Tools.Git;
using Fallout.Solutions;
using NuGet.Versioning;
using Serilog;
using Project = Fallout.Solutions.Project;

[GitHubActions(
    "continuous",
    GitHubActionsImage.WindowsLatest,
    On = new[] { GitHubActionsTrigger.Push },
    ImportSecrets = new[]
    {
        nameof(Build.GitHubToken),
        nameof(Build.PluginApiKeyCpu),
        nameof(Build.PluginApiKeyGpu),
        nameof(Build.PluginApiKeyOpenVino),
        nameof(Build.PluginApiKeyFfmpeg),
        nameof(Build.PluginApiKeySemanticSearch)
    },
    InvokedTargets = new[] { nameof(Build.Clean) },
    AutoGenerate = false)]
partial class Build : FalloutBuild
{
    internal const string ReleaseConfiguration = "Release";
    [Parameter("GitHub token used to create and upload a release")]
    [Secret]
    internal readonly string GitHubToken;

    [Parameter("API base URL used to publish plugins (defaults to localhost for local runs)")]
    internal readonly string PluginApiUrl;

    [Parameter("Fallback API key for local plugin publishing")]
    [Secret]
    internal readonly string PluginApiKey;

    [Parameter("API key for the ONNX CPU plugin")]
    [Secret]
    internal readonly string PluginApiKeyCpu;

    [Parameter("API key for the ONNX CUDA plugin")]
    [Secret]
    internal readonly string PluginApiKeyGpu;

    [Parameter("API key for the ONNX OpenVINO plugin")]
    [Secret]
    internal readonly string PluginApiKeyOpenVino;

    [Parameter("API key for the FFmpeg plugin")]
    [Secret]
    internal readonly string PluginApiKeyFfmpeg;

    [Parameter("API key for the semantic search model plugin")]
    [Secret]
    internal readonly string PluginApiKeySemanticSearch;

    [Solution]
    internal readonly Solution Solution;

    internal GitHubDraftRelease Release;

    internal Project AvaloniaProject => Solution.GetProject("Kitopia.Desktop");
    internal AbsolutePath AndroidProjectFile => RootDirectory / "src" / "Mobile" / "Kitopia.Mobile.Android" /
                                                "Kitopia.Mobile.Android.csproj";
    internal bool IsRelease => !string.IsNullOrWhiteSpace(GitHubToken);
    internal AbsolutePath ArtifactsDirectory => RootDirectory / "artifacts";
    internal string PluginPublishApiUrl =>
        (string.IsNullOrWhiteSpace(PluginApiUrl)
            ? IsRelease ? "https://api.kitopia.top:5111" : "https://localhost:5111"
            : PluginApiUrl).TrimEnd('/');
    internal bool IsLocalPluginPublish => !IsRelease &&
        Uri.TryCreate(PluginPublishApiUrl, UriKind.Absolute, out var apiUri) && apiUri.IsLoopback;

    Target Restore => _ => _
        .DependsOn(RestoreWindows, RestoreAndroid);

    Target Clean => _ => _
        .DependsOn(PackWindows, PackOnnxPlugins, PackAssetPlugins, PackAndroid, PackInstaller)
        .Executes(PublishReleaseAsync);

    Target PublishPlugins => _ => _
        .Executes(async () =>
        {
            GitTasks.Git("submodule update --init --recursive -- src/Kitopia.Desktop.PluginSdk");
            await PublishOnnxPlugins();
            await PublishAssetPlugins();
        });

    Target LocalTest => _ => _
        .DependsOn(RestoreWindows)
        .Executes(async () =>
        {
            PublishWindows("win-x64");
            await PublishOnnxPlugins();
            await PublishAssetPlugins();
            BuildInstaller("win-x64");
        });

    internal IEnumerable<AbsolutePath> PluginProjects()
    {
        yield return RootDirectory / "plugins" / "KitopiaEx" / "KitopiaEx.csproj";
        yield return RootDirectory / "plugins" / "KitopiaFfmpeg" / "KitopiaFfmpeg.csproj";
        yield return RootDirectory / "plugins" / "KitopiaSemanticSearch" / "KitopiaSemanticSearch.csproj";
        yield return RootDirectory / "plugins" / "OnnxRuntime.CPU" / "OnnxRuntime.CPU.csproj";
        yield return RootDirectory / "plugins" / "OnnxRuntime.Gpu.Win" / "OnnxRuntime.Gpu.Win.csproj";
        yield return RootDirectory / "plugins" / "OnnxRuntime.OpenVino" / "OnnxRuntime.OpenVino.csproj";
    }

    internal void RemoveSymbolsAndDocs(AbsolutePath directory)
    {
        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            if (Path.GetExtension(file) is ".pdb" or ".xml")
                File.Delete(file);
    }

    internal void UploadReleaseAsset(AbsolutePath archiveFile)
    {
        if (!IsRelease || Release is null)
            return;

        Release.UploadAsync(archiveFile).GetAwaiter().GetResult();
    }

    internal string GetPluginApiKey(string nameSign) => nameSign switch
    {
        "kitopiaonnxruntimecpu" => PluginApiKeyCpu ?? PluginApiKey,
        "kitopiaonnxruntimecuda" => PluginApiKeyGpu ?? PluginApiKey,
        "kitopiaonnxruntimeopenvino" => PluginApiKeyOpenVino ?? PluginApiKey,
        "kitopiaffmpeg" => PluginApiKeyFfmpeg ?? PluginApiKey,
        "kitopiasemanticsearch" => PluginApiKeySemanticSearch ?? PluginApiKey,
        _ => PluginApiKey
    };

    internal bool ShouldUploadPlugin(string nameSign, string version, string apiKey, string sdkRange, params string[] targetPlatforms)
    {
        using var client = CreatePluginHttpClient();
        if (IsLocalPluginPublish)
            client.Timeout = TimeSpan.FromSeconds(10);
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"{PluginPublishApiUrl}/api/v1/plugin/{Uri.EscapeDataString(nameSign)}");
        request.Headers.Add("X-API-Key", apiKey);
        using var response = client.Send(request);
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidOperationException($"No API key configured for {nameSign}.");
        var responseBody = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new InvalidOperationException($"Plugin {nameSign} is not registered on {PluginPublishApiUrl}.");
        response.EnsureSuccessStatusCode();

        using var json = JsonDocument.Parse(responseBody);
        if (json.RootElement.TryGetProperty("flag", out var responseFlag) && !responseFlag.GetBoolean())
            throw new InvalidOperationException($"Web server rejected version check for {nameSign}: {responseBody}");
        if (!json.RootElement.TryGetProperty("data", out var data))
            return true;
        var hasManagedVersion = data.TryGetProperty("latestReleaseVersion", out var managedVersion) &&
                                managedVersion.ValueKind is not JsonValueKind.Null &&
                                !string.IsNullOrWhiteSpace(managedVersion.GetString());
        var latest = hasManagedVersion
            ? managedVersion
            : data.TryGetProperty("lastVersion", out var publicVersion) ? publicVersion : default;
        if (latest.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null || string.IsNullOrWhiteSpace(latest.GetString()))
            return true;
        if (!NuGetVersion.TryParse(version, out var localVersion) ||
            !NuGetVersion.TryParse(latest.GetString(), out var remoteVersion))
            throw new InvalidOperationException($"Invalid version for {nameSign}: local {version}, remote {latest.GetString()}.");
        var comparison = VersionComparer.VersionRelease.Compare(localVersion, remoteVersion);
        if (comparison < 0)
            throw new InvalidOperationException(
                $"Plugin {nameSign} project version {version} is older than the published version {remoteVersion}.");
        if (comparison == 0)
        {
            if (targetPlatforms.Length == 0)
            {
                Log.Information("Skipping {Plugin}: version {Version} is already published", nameSign, version);
                return false;
            }

            var publishedElement = hasManagedVersion &&
                                   data.TryGetProperty("latestReleaseAvailablePlatforms", out var managedPlatforms) &&
                                   managedPlatforms.ValueKind == JsonValueKind.Array
                ? managedPlatforms
                : data.TryGetProperty("availablePlatforms", out var publicPlatforms) &&
                  publicPlatforms.ValueKind == JsonValueKind.Array
                    ? publicPlatforms
                    : default;
            var existingPlatforms = publishedElement.ValueKind == JsonValueKind.Array
                ? publishedElement.EnumerateArray()
                    .Select(item => item.GetString())
                    .Where(item => !string.IsNullOrWhiteSpace(item))
                    .Select(item => item!)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var rid in targetPlatforms.Where(existingPlatforms.Contains))
            {
                var key = hasManagedVersion ? "latestReleaseCompatibilityByPlatform" : "compatibilityByPlatform";
                if (!data.TryGetProperty(key, out var summaries) || summaries.ValueKind != JsonValueKind.Object ||
                    !summaries.TryGetProperty(rid, out var summary) || summary.ValueKind != JsonValueKind.Object ||
                    !summary.TryGetProperty("manifestVersion", out var format) || format.GetInt32() != 2 ||
                    !summary.TryGetProperty("sdkVersion", out var remoteRange) || remoteRange.GetString() != sdkRange)
                    throw new InvalidOperationException(
                        $"{nameSign} {version} ({rid}) SDK contract changed or unknown; verify backfill or bump the plugin version.");
            }
            var missingPlatforms = targetPlatforms
                .Where(target => !existingPlatforms.Contains(target))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (missingPlatforms.Length == 0)
            {
                Log.Information("Skipping {Plugin} {Version}: target platform(s) {Targets} are already published",
                    nameSign, version, string.Join(", ", targetPlatforms));
                return false;
            }

            Log.Information("Publishing {Plugin} {Version}: missing platform(s) {Missing} (published: {Published})",
                nameSign, version, string.Join(", ", missingPlatforms),
                existingPlatforms.Count == 0 ? "none" : string.Join(", ", existingPlatforms));
        }
        return true;
    }

    // Publication preflight runs before restore. Check the prediction against the resolved
    // compile reference in the output of both bundled and standalone plugin builds.
    private string OfficialSdkRange
    {
        get
        {
            var project = RootDirectory / "src" / "Kitopia.Desktop.PluginSdk" / "Kitopia.Desktop.PluginSdk.csproj";
            var sdk = NuGetVersion.Parse(XDocument.Load(project)
                .Descendants("PropertyGroup").Elements("Version").Single().Value);
            return $"[{sdk.ToNormalizedString()},{sdk.Major + 1}.0.0-0)";
        }
    }

    internal sealed record PluginContract(string NameSign, string Version, string Main, string SdkRange);

    internal static PluginContract ReadPluginContract(string projectPath, string nameSign, string sdkRange)
    {
        var properties = XDocument.Load(projectPath).Descendants("PropertyGroup").Elements().ToArray();
        var version = properties.SingleOrDefault(p => p.Name == "Version")?.Value.Trim();
        if (!NuGetVersion.TryParse(version, out _))
            throw new InvalidDataException($"{projectPath} must define its own Version.");
        var assembly = properties.SingleOrDefault(p => p.Name == "AssemblyName")?.Value.Trim()
                       ?? Path.GetFileNameWithoutExtension(projectPath);
        var manifestPath = Path.Combine(Path.GetDirectoryName(projectPath)!, "manifest.json");
        using var manifest = JsonDocument.Parse(File.ReadAllText(manifestPath), new() { AllowDuplicateProperties = false });
        var template = manifest.RootElement;
        if (template.GetProperty("NameSign").GetString() != nameSign ||
            template.TryGetProperty("ManifestVersion", out _) || template.TryGetProperty("Version", out _) ||
            template.TryGetProperty("Main", out _) || template.TryGetProperty("SdkVersion", out _) ||
            template.TryGetProperty("ScenarioNodes", out _) ||
            template.TryGetProperty("Dependencies", out var dependencies) && dependencies.TryGetProperty("Kitopia", out _))
            throw new InvalidDataException($"{manifestPath}: expected NameSign={nameSign} and no SDK-generated fields.");
        return new PluginContract(nameSign, version, assembly + ".dll", sdkRange);
    }

    internal static void StampPublishedManifestPlatforms(string manifestPath, PluginContract contract,
        IReadOnlyList<string> supportedPlatforms)
    {
        var node = JsonNode.Parse(File.ReadAllText(manifestPath), documentOptions: new() { AllowDuplicateProperties = false })?.AsObject()
                   ?? throw new InvalidDataException($"Invalid manifest JSON: {manifestPath}");
        var entry = Path.Combine(Path.GetDirectoryName(manifestPath)!, contract.Main);
        if (node["NameSign"]?.GetValue<string>() != contract.NameSign || node["ManifestVersion"]?.GetValue<int>() != 2 ||
            node["Version"]?.GetValue<string>() != contract.Version || node["Main"]?.GetValue<string>() != contract.Main ||
            node["Dependencies"]?["Kitopia"]?.GetValue<string>() != "[0.0.0]" ||
            node["SdkVersion"]?.GetValue<string>() != contract.SdkRange || !File.Exists(entry) ||
            AssemblyName.GetAssemblyName(entry).Name != Path.GetFileNameWithoutExtension(contract.Main) ||
            FileVersionInfo.GetVersionInfo(entry).ProductVersion?.Split('+')[0] != contract.Version.Split('+')[0])
            throw new InvalidDataException($"{manifestPath}: generated manifest or entry assembly does not match {contract}.");
        if (node["ScenarioNodes"] is not JsonArray { Count: <= 4096 } nodes)
            throw new InvalidDataException($"{manifestPath}: missing or oversized ScenarioNodes.");
        string previous = null;
        foreach (var item in nodes)
        {
            var id = item?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(id) || id.Length > 256 || id != id.Trim() || id.Any(char.IsControl) ||
                string.CompareOrdinal(previous, id) >= 0)
                throw new InvalidDataException($"{manifestPath}: invalid or unsorted ScenarioNodes entry '{id}'.");
            previous = id;
        }
        if (supportedPlatforms is not { Count: > 0 }) return;
        var array = new JsonArray();
        foreach (var platform in supportedPlatforms)
            array.Add(platform);
        node["SupportedPlatforms"] = array;
        File.WriteAllText(manifestPath, node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    private HttpClient CreatePluginHttpClient()
    {
        var handler = new HttpClientHandler();
        if (Uri.TryCreate(PluginPublishApiUrl, UriKind.Absolute, out var apiUri) && apiUri.IsLoopback)
            handler.ServerCertificateCustomValidationCallback = (_, _, _, _) => true;
        return new HttpClient(handler);
    }

    async Task PublishStandalonePlugin(Project project, string nameSign, string apiKey,
        string runtime = "win-x64", Func<AbsolutePath, Task> prepareOutput = null,
        IReadOnlyList<string> uploadTargets = null)
    {
        var targets = uploadTargets is { Count: > 0 }
            ? uploadTargets
            : [string.IsNullOrWhiteSpace(runtime) ? "win-x64" : runtime];
        var targetSlug = uploadTargets is { Count: > 1 } ? "any" : targets[0];
        var contract = ReadPluginContract(project.Path, nameSign, OfficialSdkRange);
        var version = contract.Version;
        if (!IsLocalPluginPublish && string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidOperationException($"No API key configured for {nameSign}.");
        var shouldUpload = true;
        try
        {
            if (!ShouldUploadPlugin(nameSign, version, apiKey, contract.SdkRange, targets.ToArray())) return;
        }
        catch (Exception exception) when (IsLocalPluginPublish &&
            exception is HttpRequestException { StatusCode: null } or OperationCanceledException)
        {
            shouldUpload = false;
            Log.Warning("Skipping upload of {Plugin} {Version}: local plugin server {ApiUrl} is unavailable. {Error}",
                nameSign, version, PluginPublishApiUrl, exception.Message);
        }

        var output = ArtifactsDirectory / "plugins" / nameSign / targetSlug;
        output.DeleteDirectory();
        PublishPlugin(project.Path, runtime, output, contract, targets);
        if (prepareOutput is not null) await prepareOutput(output);
        RemoveSymbolsAndDocs(output);

        var archive = RootDirectory /
                      $"{nameSign}_{version}_{targetSlug}.zip";
        archive.DeleteFile();
        output.ZipTo(archive, compressionLevel: CompressionLevel.SmallestSize);
        if (shouldUpload)
            UploadPluginArchive(archive, nameSign, version, apiKey, string.Join(",", targets));
    }

    internal void UploadPluginArchive(AbsolutePath archiveFile, string nameSign, string version, string apiKey,
        string targetPlatforms = "win-x64", bool rollingUpdate = true)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidOperationException(
                $"PluginApiKey is required to publish {nameSign}. Generate an API key for this plugin first.");

        using var client = CreatePluginHttpClient();
        client.Timeout = TimeSpan.FromMinutes(15);
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"{PluginPublishApiUrl}/api/v1/plugin/uploadarchive/{Uri.EscapeDataString(targetPlatforms)}/{Uri.EscapeDataString(nameSign)}/{Uri.EscapeDataString(version)}");
        request.Headers.Add("X-API-Key", apiKey);
        request.Headers.ExpectContinue = true;
        using var content = new MultipartFormDataContent();
        using var stream = File.OpenRead(archiveFile);
        using var fileContent = new StreamContent(stream);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        content.Add(fileContent, "file", archiveFile.Name);
        content.Add(new StringContent(rollingUpdate ? "true" : "false"), "rollingUpdate");
        request.Content = content;

        Log.Information("Uploading {Plugin} {Version}: {SizeMiB:F2} MiB to {ApiUrl}",
            nameSign, version, stream.Length / (1024d * 1024), PluginPublishApiUrl);
        try
        {
            using var response = client.SendAsync(request).GetAwaiter().GetResult();
            var responseBody = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            if (!response.IsSuccessStatusCode)
            {
                if (response.StatusCode == HttpStatusCode.Conflict)
                {
                    try
                    {
                        using var failure = JsonDocument.Parse(responseBody);
                        if (failure.RootElement.ValueKind == JsonValueKind.Object &&
                            failure.RootElement.TryGetProperty("flag", out var failureFlag) &&
                            failureFlag.ValueKind == JsonValueKind.False &&
                            failure.RootElement.TryGetProperty("data", out var failureCode) &&
                            failureCode.ValueKind == JsonValueKind.Number && failureCode.TryGetInt32(out var code) && code == 19)
                        {
                            throw new InvalidOperationException(
                                $"Failed to publish {nameSign} {version}: plugin or owner account storage quota is insufficient (code 19). " +
                                $"The incoming archive is {stream.Length / (1024d * 1024):F2} MiB. " +
                                "Existing releases and revisions also count toward the quota. " +
                                "Increase this plugin's quota in Admin > Plugins and, if needed, its owner's quota in Admin > Users, then retry.");
                        }
                    }
                    catch (JsonException)
                    {
                        // Preserve the HTTP status and body for non-JSON failures.
                    }
                }
                throw new InvalidOperationException(
                    $"Failed to publish {nameSign} {version}: {(int)response.StatusCode} {response.ReasonPhrase}. {responseBody}");
            }

            using var json = JsonDocument.Parse(responseBody);
            if (json.RootElement.TryGetProperty("flag", out var flag) && !flag.GetBoolean())
                throw new InvalidOperationException($"Web server rejected {nameSign} {version}: {responseBody}");
        }
        catch (Exception exception) when (IsLocalPluginPublish &&
            exception is HttpRequestException { StatusCode: null } or OperationCanceledException)
        {
            Log.Warning("Skipping upload of {Plugin} {Version}: local plugin server {ApiUrl} is unavailable. " +
                        "Archive retained at {Archive}. {Error}",
                nameSign, version, PluginPublishApiUrl, archiveFile, exception.Message);
            return;
        }
        catch (HttpRequestException exception)
        {
            throw new InvalidOperationException(
                $"Upload of {nameSign} {version} ({stream.Length / (1024d * 1024):F2} MiB) to {PluginPublishApiUrl} failed. " +
                "Check the server logs and request body size limits on the server and any reverse proxy.", exception);
        }
        catch (OperationCanceledException exception)
        {
            throw new InvalidOperationException(
                $"Upload of {nameSign} {version} to {PluginPublishApiUrl} timed out after 15 minutes.", exception);
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException($"Web server returned invalid JSON for {nameSign} {version}.", exception);
        }
        Log.Information("Published plugin {Plugin} {Version} to {ApiUrl}", nameSign, version, PluginPublishApiUrl);
    }

    public static int Main() => Execute<Build>(x => x.IsRelease ? x.Clean : x.LocalTest);
}
