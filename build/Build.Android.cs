using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using Fallout.Common;
using Fallout.Common.IO;
using Fallout.Solutions;
using Fallout.Common.Tools.DotNet;
using Serilog;
using static Fallout.Common.Tools.DotNet.DotNetTasks;

partial class Build
{
    Target RestoreAndroid => _ => _
        .Executes(() => DotNetRestore(c => c.SetProjectFile(AndroidProjectFile)));

    Target PackAndroidX64 => _ => _
        .DependsOn(CreateRelease, RestoreAndroid)
        .OnlyWhenDynamic(() => Release is not null)
        .Executes(() => PublishAndroid("android-x64"));

    Target PackAndroidArm64 => _ => _
        .DependsOn(CreateRelease, RestoreAndroid)
        .OnlyWhenDynamic(() => Release is not null)
        .Executes(() => PublishAndroid("android-arm64"));

    Target StageAndroid => _ => _
        .Executes(() => PublishAndroid());

    Target PackAndroid => _ => _
        .DependsOn(CreateRelease, RestoreAndroid)
        .OnlyWhenDynamic(() => Release is not null)
        .Executes(() => PublishAndroid());

    void PublishAndroid(string runtime = null)
    {
        var output = ArtifactsDirectory / "android" / (runtime ?? "universal");
        output.DeleteDirectory();
        var androidSdkDirectory = ResolveAndroidSdkDirectory();

        // SignAndroidPackage builds each NativeAOT RID. The generic Publish target then tries
        // to copy a single RID-less .so that does not exist for a universal APK.
        DotNetMSBuild(c =>
        {
            c = c
                .SetTargetPath(AndroidProjectFile)
                .EnableRestore()
                .SetTargets("SignAndroidPackage")
                .SetConfiguration(ReleaseConfiguration)
                .SetProperty("ArtifactsPath", output)
                .SetProperty("AndroidPackageFormats", "apk")
                .SetProperty("PublishAot", true);

            if (runtime is not null)
                c = c.SetProperty("RuntimeIdentifier", runtime);

            return androidSdkDirectory is null
                ? c
                : c.SetProperty("AndroidSdkDirectory", androidSdkDirectory);
        });

        var apk = Directory.EnumerateFiles(output / "bin", "*-Signed.apk", SearchOption.AllDirectories).SingleOrDefault()
                  ?? throw new InvalidOperationException($"Android build did not produce a signed APK: {output}");
        if (runtime is null)
            ValidateUniversalApk(apk);

        var artifact = RootDirectory / (runtime is null ? GitHubDraftRelease.UniversalApk : $"Kitopia.Mobile_{runtime}.apk");
        artifact.DeleteFile();
        File.Copy(apk, artifact);
        Log.Information("Created Android artifact {Artifact}", artifact);
        UploadReleaseAsset(artifact);
    }

    internal static void ValidateUniversalApk(string path)
    {
        using var apk = ZipFile.OpenRead(path);
        foreach (var abi in new[] { "arm64-v8a", "x86_64" })
            if (apk.GetEntry($"lib/{abi}/libKitopia.Mobile.Android.so") is not { Length: > 0 })
                throw new InvalidDataException($"Missing NativeAOT application library for {abi} in {path}.");
    }

    static string ResolveAndroidSdkDirectory()
    {
        foreach (var variableName in new[] { "ANDROID_SDK_ROOT", "ANDROID_HOME" })
        {
            var configuredPath = Environment.GetEnvironmentVariable(variableName);
            if (!string.IsNullOrWhiteSpace(configuredPath) && Directory.Exists(configuredPath))
                return configuredPath;
        }

        if (!OperatingSystem.IsWindows())
            return null;

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var userSdk = Path.Combine(localAppData, "Android", "Sdk");
        return Directory.Exists(Path.Combine(userSdk, "ndk")) ? userSdk : null;
    }
}
