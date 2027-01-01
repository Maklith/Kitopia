using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Feature.Localization;
using PluginCore;
using NuGet.Versioning;
using Serilog;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace Kitopia.Desktop.Features.Services.Plugin;

public class PluginDiscoveryService
{
    private static readonly ILogger Logger = LogManager.Logger.ForContext<PluginDiscoveryService>();
    private static readonly System.Text.Json.JsonSerializerOptions ManifestOptions = new() { AllowDuplicateProperties = false };

    public static List<PluginLocalInfo> DiscoverPlugins(string pluginsPath, bool handleRemovals = false)
    {
        var candidates = new List<PluginLocalInfo>();
        var pluginsDirectoryInfo = new DirectoryInfo(pluginsPath);

        if (!pluginsDirectoryInfo.Exists)
        {
            Logger.Debug($"插件目录不存在创建{pluginsDirectoryInfo.FullName}");
            pluginsDirectoryInfo.Create();
            return candidates;
        }

        if (handleRemovals)
        {
            foreach (var removed in pluginsDirectoryInfo.EnumerateDirectories(".remove-*"))
            {
                var suffix = removed.Name.LastIndexOf('-');
                if (suffix <= ".remove-".Length || !Guid.TryParseExact(removed.Name[(suffix + 1)..], "N", out _)) continue;
                try { removed.Delete(true); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                { Logger.Warning(exception, "清理已移出的插件目录失败：{Path}", removed.FullName); }
            }
            foreach (var backup in pluginsDirectoryInfo.EnumerateDirectories(".backup-*"))
            {
                // Recover a crash between moving the old directory aside and activating the new one.
                var suffix = backup.Name.LastIndexOf('-');
                if (suffix <= ".backup-".Length || !Guid.TryParseExact(backup.Name[(suffix + 1)..], "N", out _)) continue;
                var originalName = backup.Name[".backup-".Length..suffix];
                try
                {
                    ValidatePluginSign(originalName);
                    var target = Path.Combine(pluginsPath, originalName);
                    var rollback = Path.Combine(target, ".rollback");
                    if (Directory.Exists(target) &&
                        (!File.Exists(rollback) || File.ReadAllText(rollback).Trim() != backup.Name)) continue;
                    _ = ReadPlugin(backup.FullName);
                    if (Directory.Exists(target)) RemovePluginDirectory(target);
                    Directory.Move(backup.FullName, target);
                    Logger.Warning("已恢复中断的插件安装：{Plugin}", originalName);
                }
                catch (Exception exception) { Logger.Error(exception, "恢复插件备份失败：{Path}", backup.FullName); }
            }
        }

        var directories = new List<string>();
        foreach (var directoryInfo in pluginsDirectoryInfo.EnumerateDirectories())
        {
            if (directoryInfo.Name.StartsWith('.')) continue;
            if (handleRemovals && !PluginReleaseRules.IsHostBundled(directoryInfo.Name) &&
                File.Exists(Path.Combine(directoryInfo.FullName, ".remove")) &&
                !File.Exists(Path.Combine(directoryInfo.FullName, ".update")))
            {
                try
                {
                    RemovePluginDirectory(directoryInfo.FullName);
                }
                catch (Exception e)
                {
                    Logger.Error(e, "删除插件目录失败");
                }
                continue;
            }

            directories.Add(directoryInfo.FullName);
        }

        // Recovery/removal must stay serial. Read independent packages in directory order,
        // without trusting timestamps or keeping mutable manifests across discoveries.
        static PluginLocalInfo? ReadCandidate(string directory)
        {
            try { return ReadPlugin(directory); }
            catch (FileNotFoundException error) when (error.FileName == Path.Combine(directory, "manifest.json"))
            {
                return null;
            }
            catch (Exception error)
            {
                Logger.Error(error, "读取插件元数据错误: {Directory}", directory);
                return null;
            }
        }

        IEnumerable<PluginLocalInfo?> packages = directories.Count < 4
            ? directories.Select(ReadCandidate)
            : directories.AsParallel().AsOrdered().WithDegreeOfParallelism(Math.Min(Environment.ProcessorCount, 4))
                .Select(ReadCandidate);
        foreach (var package in packages)
            if (package is not null) candidates.Add(package);

        var duplicates = candidates.GroupBy(plugin => plugin.ToPlgString(), StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var duplicate in duplicates) Logger.Error("存在重复插件标识 {Plugin}，已跳过这些目录", duplicate);
        candidates.RemoveAll(plugin => duplicates.Contains(plugin.ToPlgString()));
        return candidates;
    }

    internal static void RemovePluginDirectory(string directory)
    {
        directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var removed = Path.Combine(Path.GetDirectoryName(directory)!,
            $".remove-{Path.GetFileName(directory)}-{Guid.NewGuid():N}");
        // A locked DLL must not leave a live plugin directory with its manifest already deleted.
        Directory.Move(directory, removed);
        try { Directory.Delete(removed, true); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        { Logger.Warning(exception, "插件已移出，剩余文件将在下次启动时清理：{Path}", removed); }
    }

    internal static PluginLocalInfo ReadPlugin(string directory)
    {
        var manifest = JsonSerializer.Deserialize<PluginManifest>(File.ReadAllText(Path.Combine(directory, "manifest.json")),
            ManifestOptions)
                       ?? throw new InvalidDataException("插件清单为空。");
        ValidatePluginSign(manifest.NameSign);
        if (!NuGetVersion.TryParse(manifest.Version, out _))
            throw new InvalidDataException($"插件版本无效：{manifest.Version}");
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)) + Path.DirectorySeparatorChar;
        var main = Path.GetFullPath(Path.Combine(root, manifest.Main));
        if (!main.StartsWith(root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidDataException($"插件入口无效：{manifest.Main}");
        if (manifest.Dependencies is null) throw new InvalidDataException("插件依赖不能为空。");
        if (manifest.OptionalDependencies is null) throw new InvalidDataException("插件可选依赖不能为空。");
        if (manifest.OptionalDependencies.Keys.Any(manifest.Dependencies.ContainsKey))
            throw new InvalidDataException("插件依赖不能同时声明为必需和可选。");
        foreach (var dependencies in new[] { manifest.Dependencies, manifest.OptionalDependencies })
        foreach (var (dependency, requirement) in dependencies)
        {
            var range = requirement?.Trim();
            // Convert unambiguous legacy caret declarations at the manifest boundary.
            // All runtime dependency checks use NuGet ranges.
            if (range?.StartsWith('^') == true && NuGetVersion.TryParse(range[1..], out var minimum))
            {
                var upper = minimum.Major > 0 ? new NuGetVersion(minimum.Major + 1, 0, 0)
                    : minimum.Minor > 0 ? new NuGetVersion(0, minimum.Minor + 1, 0)
                    : new NuGetVersion(0, 0, minimum.Patch + 1);
                range = dependency == "Kitopia" && range == "^0.0.0"
                    ? "*"
                    : new VersionRange(minimum, true, upper, false).ToNormalizedString();
                dependencies[dependency] = range;
            }
            if (string.IsNullOrEmpty(range) || !VersionRange.TryParse(range, out _))
                throw new InvalidDataException($"插件 {manifest.NameSign} 的依赖 {dependency} 版本范围无效：{requirement}。请使用 NuGet 语法，例如 [1.0.0,2.0.0)。");
        }
        if (manifest.ManifestVersion == 2 &&
            (!manifest.Dependencies.Remove("Kitopia", out var guard) || guard != "[0.0.0]" ||
             manifest.SupportedPlatforms is not { Count: > 0 }))
            throw new InvalidDataException("Invalid v2 manifest: missing legacy guard or platforms.");
        string? hostError;
        try { hostError = InspectHostRequirements(main, manifest); }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException)
        {
            throw new InvalidDataException($"插件入口无效：{manifest.Main}", error);
        }
        var supportedPlatforms = (manifest.SupportedPlatforms ?? [])
            .Select(PluginNetworkService.NormalizePlatformIdentifier)
            .Where(static item => !string.IsNullOrWhiteSpace(item))
            .Select(static item => item!)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var isPlatformCompatible = PluginNetworkService.SupportsCurrentPlatform(supportedPlatforms,
            allowEmpty: manifest.ManifestVersion == 1);

        return new PluginLocalInfo
        {
            PluginBaseInfo = manifest.ToPluginBaseInfo(),
            Path = root,
            FullPath = main,
            SupportedPlatforms = supportedPlatforms,
            IsPlatformCompatible = isPlatformCompatible,
            HostCompatibilityError = hostError,
            LoadFailed = !isPlatformCompatible || hostError is not null,
            LoadFailedReason = isPlatformCompatible
                ? hostError
                : CreateUnsupportedPlatformMessage(supportedPlatforms)
        };
    }

    private static string? InspectHostRequirements(string main, PluginManifest manifest)
    {
        // Read metadata only. Never load unverified plugin code into the default context.
        using var file = File.OpenRead(main);
        using var pe = new PEReader(file);
        var metadata = pe.GetMetadataReader();
        if (!metadata.IsAssembly) throw new BadImageFormatException(main);
        if (!PluginDependencyService.SupportsHost(manifest.ManifestVersion, manifest.SdkVersion, manifest.Dependencies))
            return manifest.ManifestVersion switch
            {
                1 when manifest.SdkVersion is null => Lang.Format("lang.kitopia.plugins.host_range",
                    ConfigManger.Version, manifest.Dependencies["Kitopia"]),
                2 => Lang.Format("lang.kitopia.plugins.sdk_range", ServiceManager.SdkVersion, manifest.SdkVersion ?? "-"),
                _ => Lang.Format("lang.kitopia.plugins.manifest_version", manifest.ManifestVersion)
            };

        // A legacy product range cannot establish ABI compatibility. Detect removed SDK types
        // (including IToastService and ToastRequest) before running even the plugin initializer.
        var sdk = typeof(IPlugin).Assembly;
        foreach (var handle in metadata.TypeReferences)
        {
            var type = metadata.GetTypeReference(handle);
            if (type.ResolutionScope.Kind != HandleKind.AssemblyReference) continue;
            var reference = metadata.GetAssemblyReference((AssemblyReferenceHandle)type.ResolutionScope);
            if (!metadata.StringComparer.Equals(reference.Name, "PluginCore")) continue;
            var name = metadata.GetString(type.Namespace) + "." + metadata.GetString(type.Name);
            if (sdk.GetType(name) is null)
                return Lang.Format("lang.kitopia.plugins.sdk_type_missing", ServiceManager.SdkVersion, name);
        }
        return null;
    }

    internal static string CreateUnsupportedPlatformMessage(IReadOnlyList<string> supportedPlatforms)
    {
        var current = PluginInfoUiHelper.FormatPlatformName(PluginNetworkService.GetCurrentRuntimeIdentifier());
        var supported = string.Join(", ",
            supportedPlatforms.Select(PluginInfoUiHelper.FormatPlatformName).Distinct(StringComparer.Ordinal));
        return Lang.Format("lang.kitopia.plugins.unsupported_platform_reason", current, supported);
    }

    internal static void ValidatePluginSign(string sign)
    {
        if (string.IsNullOrWhiteSpace(sign) || sign.StartsWith('.') || sign != Path.GetFileName(sign) ||
            sign.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || sign.Contains('/') || sign.Contains('\\'))
            throw new InvalidDataException($"插件标识无效：{sign}");
    }
}
