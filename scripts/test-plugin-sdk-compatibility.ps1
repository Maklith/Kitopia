#requires -Version 7.4
# Offline by default. CI may fetch missing submodule commits and restore NuGet packages.
param([switch] $AllowDownload)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = Split-Path $PSScriptRoot
$sdk = Join-Path $root 'src/Kitopia.Desktop.PluginSdk'
$fixture = Join-Path $root 'tests/Kitopia.PluginSdk.Compatibility'
$work = Join-Path $root "artifacts/sdk-compat/$([guid]::NewGuid().ToString('N'))"

# Raise the supported floor deliberately, including its external build properties.
$baseline = 'ce30283ee7a394a97e558ba5309d37fbd9098b78'
$baselineProps = @('-p:KitopiaVersion=1.9.0', '-p:AvaloniaVersion=12.1.2')
$legacy = 'b19133763a9c93ddcfd4eed7990e1fa0db6bc8f8'

function Export-Sdk($commit, $directory) {
    if ($AllowDownload -and ($commit | git -C $sdk cat-file '--batch-check=%(objecttype)') -ne 'commit') {
        git -C $sdk fetch --no-tags --depth=1 origin $commit
    }
    git -C $sdk archive --format=zip "--output=$directory.zip" $commit
    [IO.Compression.ZipFile]::ExtractToDirectory("$directory.zip", $directory)
}

function Assert-Manifest($output, $sdkVersion) {
    $manifest = Get-Content -Raw "$output/manifest.json" | ConvertFrom-Json
    if ($manifest.ManifestVersion -ne 2 -or $manifest.SdkVersion -cne "[$sdkVersion,3.0.0-0)" -or
        $manifest.Version -cne '1.7.0-rc.1' -or $manifest.Main -cne 'Fixture.Entry.dll' -or
        !(Test-Path "$output/Fixture.Entry.dll") -or $manifest.Dependencies.Kitopia -cne '[0.0.0]' -or
        $manifest.Dependencies.required -cne '[2.2,3.0)' -or $manifest.OptionalDependencies.optional -cne '1.2.*' -or
        $manifest.OptionalDependencyDescriptions.optional -cne 'Optional feature' -or
        $manifest.ScenarioNodes -isnot [array] -or
        ($manifest.ScenarioNodes -join ',') -cne 'a.second,legacy.a,legacy.z,overload,z.first') {
        throw "Wrong generated plugin contract in $output for SDK $sdkVersion."
    }
}

function Assert-Rejected($project, $options, $expected) {
    $PSNativeCommandUseErrorActionPreference = $false
    $result = dotnet build $project @build @options --no-restore 2>&1 | Out-String
    if (!$LASTEXITCODE -or !$result.Contains($expected)) {
        throw "Expected build failure containing '$expected'. Output: $result"
    }
}

$source = @()
if (!$AllowDownload) {
    $packages = dotnet nuget locals global-packages --list --force-english-output
    $source = @('--source', ($packages -replace '^global-packages: ', ''))
}
# MSBuild workers and the Avalonia build statistics collector can hold the temporary checkout open.
$build = @('-c', 'Release', '--nologo', '--disable-build-servers', '-m:1', '-clp:ErrorsOnly;NoSummary',
    '-p:NuGetAudit=false', '-p:UsedAvaloniaProducts=') + $source
$tools = Join-Path $work 'tools'
New-Item -ItemType Directory -Path $work | Out-Null
try {
    Export-Sdk $baseline "$work/baseline"
    Export-Sdk $legacy "$work/legacy"
    dotnet tool install Microsoft.DotNet.ApiCompat.Tool --version 10.0.100 --tool-path $tools --allow-roll-forward @source

    dotnet build "$fixture/Plugin/Plugin.csproj" @build @baselineProps --artifacts-path "$work/old" `
        "-p:BaselineProject=$work/baseline/Kitopia.Desktop.PluginSdk.csproj"
    dotnet build "$fixture/Host/Host.csproj" @build --artifacts-path "$work/new"
    $plugin = "$work/old/bin/Plugin/release"
    $runner = "$work/new/bin/Host/release"
    $apiCompat = Join-Path $tools 'apicompat'
    Write-Host "Checking PluginCore against $baseline (Kitopia 1.9.0)"
    & $apiCompat -l "$plugin/PluginCore.dll" -r "$runner/PluginCore.dll" --lref "$plugin,$runner/refs" --rref "$runner,$runner/refs"

    # Negative control: an unrelated tool/build failure is not proof of the known API break.
    dotnet build "$work/legacy/Kitopia.Desktop.PluginSdk.csproj" @build --artifacts-path "$work/pre-toast-removal" `
        -p:KitopiaVersion=1.8.2 -p:AvaloniaVersion=12.1.2 -p:CopyLocalLockFileAssemblies=true
    $old = "$work/pre-toast-removal/bin/Kitopia.Desktop.PluginSdk/release"
    $PSNativeCommandUseErrorActionPreference = $false
    $report = & $apiCompat -l "$old/PluginCore.dll" -r "$runner/PluginCore.dll" `
        --lref "$old,$runner/refs" --rref "$runner,$runner/refs" 2>&1 | Out-String
    $PSNativeCommandUseErrorActionPreference = $true
    if (!$LASTEXITCODE -or $report -notmatch 'CP0001.*PluginCore\.IToastService' -or $report -notmatch 'CP0001.*PluginCore\.ToastRequest') {
        throw "Expected missing legacy notification types for $legacy. ApiCompat output: $report"
    }
    Write-Host 'Confirmed b191337 incompatibility: IToastService and ToastRequest removed (CP0001).'
    dotnet "$runner/Host.dll" "$plugin/Plugin.dll"

    $project = "$fixture/Plugin/Plugin.csproj"
    $template = Get-FileHash "$fixture/Plugin/manifest.json"
    $sdkVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo("$runner/PluginCore.dll").ProductVersion.Split('+')[0]
    dotnet publish $project @build --artifacts-path "$work/project" -o "$work/project-published"
    Assert-Manifest "$work/project/bin/Plugin/release" $sdkVersion
    Assert-Manifest "$work/project-published" $sdkVersion

    # Change the resolved package without cleaning the consumer or editing its manifest.
    $cache = (dotnet nuget locals global-packages --list --force-english-output) -replace '^global-packages: ', ''
    foreach ($version in '2.4.1-rc.2', '2.5.0') {
        dotnet pack "$sdk/Kitopia.Desktop.PluginSdk.csproj" @build --artifacts-path "$work/package" `
            "-p:Version=$version" -o "$work/feed"
        $package = @('--source', "$work/feed", "-p:FixtureSdk=$version", "-p:RestorePackagesPath=$work/packages",
            "-p:RestoreFallbackFolders=$cache")
        dotnet publish $project @build @package --artifacts-path "$work/consumer" -o "$work/published"
        Assert-Manifest "$work/consumer/bin/Plugin/release" $version
        Assert-Manifest "$work/published" $version
    }
    if ((Get-FileHash $template.Path).Hash -ne $template.Hash) { throw 'PluginCore modified the source manifest.' }
    Write-Host 'Verified project and NuGet manifests, SDK upgrade and scenario IDs/aliases.'

    $invalid = @{
        MISSING_ID = 'must be non-blank'; BLANK_ID = 'must be non-blank'; BLANK_ALIAS = 'must be non-blank'
        DUPLICATE_ID = "duplicate ScenarioMethod Id or alias 'z.first'"
        INHERITED_ID = "duplicate ScenarioMethod Id or alias 'inherited'"
        ALIAS_ID = "duplicate ScenarioMethod Id or alias 'a.second'"
        ALIAS_ALIAS = "duplicate ScenarioMethod Id or alias 'legacy.a'"
        PRIVATE_METHOD = 'ScenarioMethod requires a public method'; NO_TOKEN = 'CancellationToken? last'
        PADDED_ID = 'without surrounding whitespace'; CONTROL_ALIAS = 'control characters'; LONG_ID = 'at most 256 characters'
    }
    foreach ($case in $invalid.Keys) {
        Assert-Rejected $project ($package + @('--artifacts-path', "$work/consumer", "-p:InvalidScenario=$case")) $invalid[$case]
    }
    Assert-Rejected $project @('--artifacts-path', "$work/project", '-p:InvalidScenario=ALIAS_ALIAS') $invalid.ALIAS_ALIAS

    # Older v2 templates may repeat generated fields, but never override them.
    $upgrade = New-Item -ItemType Directory "$work/upgrade"
    Copy-Item "$fixture/Plugin/*.cs", "$fixture/Plugin/Plugin.csproj" -Destination $upgrade
    $legacyTemplate = Get-Content -Raw $template.Path | ConvertFrom-Json -AsHashtable
    $legacyTemplate.ManifestVersion = 2
    $legacyTemplate.Main = 'Fixture.Entry.dll'
    $legacyTemplate.Version = '1.7.0-rc.1'
    $legacyTemplate.Dependencies.Kitopia = '[0.0.0]'
    $legacyTemplate | ConvertTo-Json | Set-Content "$upgrade/manifest.json"
    $options = $package + @('--artifacts-path', "$work/upgrade-output")
    dotnet build "$upgrade/Plugin.csproj" @build @options
    Assert-Manifest "$work/upgrade-output/bin/Plugin/release" $version
    foreach ($field in 'Main', 'Version', 'ManifestVersion', 'SdkVersion', 'ScenarioNodes', 'Kitopia') {
        $target = if ($field -eq 'Kitopia') { $legacyTemplate.Dependencies } else { $legacyTemplate }
        $before = $target[$field]
        $target[$field] = 'conflict'
        $legacyTemplate | ConvertTo-Json | Set-Content "$upgrade/manifest.json"
        $expected = if ($field -in 'SdkVersion', 'ScenarioNodes') { 'Remove SdkVersion and ScenarioNodes' } else { "Remove conflicting $field" }
        Assert-Rejected "$upgrade/Plugin.csproj" $options $expected
        if ($null -eq $before) { $target.Remove($field) } else { $target[$field] = $before }
    }
    $legacyTemplate | ConvertTo-Json | Set-Content "$upgrade/manifest.json"
    # Five IDs in ScenarioNodes.cs, plus one ID of length 256 and its aliases.
    foreach ($count in 4090, 4091) {
        $aliases = (1..$count | ForEach-Object { '"alias.' + $_ + '"' }) -join ','
        @"
using PluginCore.CustomScenario.Attribute.Scenario;
public sealed class BoundaryNodes
{
    [ScenarioMethod("boundary", Id = "$('a' * 256)", Aliases = [$aliases])]
    public void Run(CancellationToken token) { }
}
"@ | Set-Content "$upgrade/BoundaryNodes.cs"
        if ($count -eq 4090) {
            dotnet build "$upgrade/Plugin.csproj" @build @options --no-restore
            $boundary = Get-Content -Raw "$work/upgrade-output/bin/Plugin/release/manifest.json" | ConvertFrom-Json
            if ($boundary.ScenarioNodes.Count -ne 4096) { throw 'Incorrect ScenarioNodes boundary count.' }
        } else {
            Assert-Rejected "$upgrade/Plugin.csproj" $options 'exceeds 4096 IDs including aliases'
        }
    }
    Write-Host 'Confirmed rejection of invalid nodes, collisions and conflicting manifest fields.'
} finally {
    Remove-Item -LiteralPath $work -Recurse -Force
}

# GitHub Actions propagates LASTEXITCODE, including the final expected build rejection.
exit 0
