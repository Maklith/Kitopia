using System;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fallout.Common;
using Fallout.Common.IO;
using Fallout.Solutions;
using Fallout.Common.Tools.PowerShell;
using Kitopia.Feature.Downloads;
using Serilog;

partial class Build
{
    [Parameter("Windows RID to stage without publishing: win-x64 or win-arm64")]
    readonly string WindowsRuntime;

    Target StageWindows => _ => _
        .Executes(() =>
        {
            PublishWindows(WindowsRuntime);
            BuildInstaller(WindowsRuntime, stageOnly: true);
        });

    Target PackInstallerX64 => _ => _
        .DependsOn(CreateRelease, PackWindowsX64)
        .OnlyWhenDynamic(() => Release is not null)
        .Executes(() => BuildInstaller("win-x64"));

    Target PackInstallerArm64 => _ => _
        .DependsOn(CreateRelease, PackWindowsArm64)
        .OnlyWhenDynamic(() => Release is not null)
        .Executes(() => BuildInstaller("win-arm64"));

    Target PackInstaller => _ => _
        .DependsOn(PackInstallerX64, PackInstallerArm64)
        .OnlyWhenDynamic(() => Release is not null);

    // Compatibility alias for the previous x64-only installer target.
    Target BuildNativeInstaller => _ => _
        .DependsOn(PackInstallerX64)
        .OnlyWhenDynamic(() => Release is not null);

    void BuildInstaller(string runtime, bool stageOnly = false)
    {
        var rustTarget = runtime switch
        {
            "win-x64" => "x86_64-pc-windows-msvc",
            "win-arm64" => "aarch64-pc-windows-msvc",
            _ => throw new ArgumentOutOfRangeException(nameof(runtime))
        };
        PrepareInstallerAssets(runtime);
        PowerShellTasks.PowerShell(
            $"scripts/build_release.ps1 -Target {rustTarget}",
            RootDirectory / "installer" / "ModernInstallerR");

        var installer = RootDirectory / "installer" / "ModernInstallerR" / "dist" / rustTarget / "ModernInstaller.exe";
        var artifact = RootDirectory /
                       $"Kitopia{AvaloniaProject.GetProperty("Version")}_{runtime}_Installer.exe";
        artifact.DeleteFile();
        File.Copy(installer, artifact);
        Log.Information("Created {Runtime} installer {Installer}", runtime, artifact);
        if (!stageOnly)
            PublishInstaller(runtime, artifact);
    }

    void PublishInstaller(string runtime, AbsolutePath artifact)
    {
        if (runtime == "win-x64")
        {
            // Existing x64 clients only know the legacy asset name.
            var legacyArtifact = RootDirectory /
                                 $"Kitopia{AvaloniaProject.GetProperty("Version")}_Installer.exe";
            legacyArtifact.DeleteFile();
            File.Copy(artifact, legacyArtifact);
            Log.Information("Created legacy update installer {Installer}", legacyArtifact);
            UploadReleaseAsset(legacyArtifact);
        }

        if (IsRelease && Release is not null)
        {
            var (size, sha256) = Release.UploadAsync(artifact).GetAwaiter().GetResult();
            var draft = Release.Draft;
            var signed = SignInstaller(draft.TagName, draft.Prerelease, draft.Body, runtime, size, sha256);
            var sidecar = RootDirectory / (artifact.Name + ".manifest.json");
            File.WriteAllBytes(sidecar, JsonSerializer.SerializeToUtf8Bytes(signed, ArtifactProtocol.Json));
            UploadReleaseAsset(sidecar);
        }
    }

    void PrepareInstallerAssets(string runtime)
    {
        var installerAssets = RootDirectory / "installer" / "ModernInstallerR" / "installer_assets";
        installerAssets.CreateDirectory();
        foreach (var file in (RootDirectory / "build" / "InstallerAssets").GetFiles())
            File.Copy(file, installerAssets / file.Name, true);

        WriteInstallerInfo(installerAssets / "info.json", runtime);

        var staging = ArtifactsDirectory / "installer-input" / runtime;
        staging.DeleteDirectory();
        CopyDirectory(ArtifactsDirectory / "windows" / runtime, staging);

        // The Rust installer applies Zstandard to each archive; stored ZIP entries avoid double compression.
        var pluginsArchive = installerAssets / "plugins.zip";
        pluginsArchive.DeleteFile();
        (staging / "plugins").ZipTo(pluginsArchive,
            compressionLevel: CompressionLevel.NoCompression, fileMode: FileMode.Create);
        (staging / "plugins").DeleteDirectory();

        var ocrModelArchive = installerAssets / "Ocr.zip";
        ocrModelArchive.DeleteFile();
        (staging / "Ocr").ZipTo(ocrModelArchive,
            compressionLevel: CompressionLevel.NoCompression, fileMode: FileMode.Create);
        (staging / "Ocr").DeleteDirectory();

        var appArchive = installerAssets / "App.zip";
        appArchive.DeleteFile();
        staging.ZipTo(appArchive, compressionLevel: CompressionLevel.NoCompression, fileMode: FileMode.Create);
    }

    void WriteInstallerInfo(AbsolutePath infoPath, string runtime)
    {
        var architecture = runtime switch
        {
            "win-x64" => "x64",
            "win-arm64" => "ARM64",
            _ => throw new ArgumentOutOfRangeException(nameof(runtime), runtime, "Unsupported installer runtime")
        };

        var info = JsonNode.Parse(File.ReadAllText(infoPath))?.AsObject()
                   ?? throw new InvalidDataException($"Invalid installer info JSON: {infoPath}");
        info["DisplayVersion"] = AvaloniaProject.GetProperty("Version");
        info["Is64"] = true;

        // Pin version and SHA-512 together from dotnet/release-metadata/10.0/releases.json (windowsdesktop.files).
        var release = info["WindowsDesktopRuntime"];
        var version = release?["Version"]?.GetValue<string>();
        var sha512 = release?["Sha512"]?[runtime]?.GetValue<string>();
        if (!System.Version.TryParse(version, out var parsed) || parsed.Major != 10 || parsed.Minor != 0 ||
            parsed.Build < 0 || parsed.Revision >= 0 || parsed.ToString() != version ||
            sha512 is not { Length: 128 } || sha512.AsSpan().ContainsAnyExcept("0123456789abcdefABCDEF"))
            throw new InvalidDataException($"Invalid Windows Desktop Runtime release or SHA-512 for {runtime}.");
        info.Remove("WindowsDesktopRuntime");
        var fileName = $"windowsdesktop-runtime-{version}-{runtime}.exe";

        var dependency = info["InstallDependencies"]?.AsArray()[0]?.AsObject()
                         ?? throw new InvalidDataException("Installer info has no install dependency entry.");
        dependency["Name"] = $".NET 10 Windows Desktop Runtime ({architecture})";
        dependency["Url"] = $"https://builds.dotnet.microsoft.com/dotnet/WindowsDesktop/{version}/{fileName}";
        dependency["FileName"] = fileName;
        dependency["Sha512"] = sha512;

        File.WriteAllText(infoPath, info.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    internal static void CopyDirectory(AbsolutePath source, AbsolutePath destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, directory)));
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            File.Copy(file, Path.Combine(destination, Path.GetRelativePath(source, file)), true);
    }
}
