# Build and verification

Paths in backticks are relative to the repository root unless stated otherwise.

Run commands from the repository root unless stated otherwise. The root `global.json` selects the latest installed stable .NET 10 SDK feature band; use the same SDK in the IDE and CLI so incremental builds agree on generated runtime configuration files. Android requires the Android workload and SDK; iOS requires the corresponding workload, macOS and Xcode. Full solution builds include mobile and Windows packaging projects, so choose a project for routine checks.

### Targeted .NET Builds

```powershell
dotnet restore "src/Kitopia.Desktop/Kitopia.Desktop.csproj"
dotnet build "src/Kitopia.Desktop/Kitopia.Desktop.csproj" -c Debug
dotnet build "src/Kitopia.Desktop.Features/Kitopia.Desktop.Features.csproj" -c Debug -f net10.0
dotnet build "src/Kitopia.Feature/Kitopia.Feature.csproj" -c Debug
dotnet build "src/Kitopia.Feature.Avalonia/Kitopia.Feature.Avalonia.csproj" -c Debug
dotnet build "src/Mobile/Kitopia.Mobile/Kitopia.Mobile.csproj" -c Debug
dotnet build "src/Mobile/Kitopia.Mobile.Android/Kitopia.Mobile.Android.csproj" -c Debug -r android-arm64
```

Windows desktop Debug builds keep optional large assets in separate plugins. The `KitopiaFfmpeg` plugin project prepares its LGPL bundle through `BundleFfmpeg`; the first build can download dependencies. The `KitopiaSemanticSearch` plugin project publishes EmbeddingGemma 2, including its native ONNX external-data shards. The client continues to copy OCR assets into local application data. EmbeddingGemma 2 shards remain below GitHub's 100 MiB file limit, with one intact 64 MiB embedding tensor. Git LFS and runtime merging are not required.

Compression tests resolve the prepared FFmpeg bundle from `artifacts/ffmpeg/<rid>/tools/ffmpeg` through `tests/Kitopia.Tests.Desktop/Services/FfmpegTestAssets.cs`. Prepare that bundle explicitly before running native compression tests; client and test builds do not build the optional asset plugins automatically.

When all platform prerequisites are available:

```powershell
dotnet restore "Kitopia.sln"
dotnet build "Kitopia.sln" -c Debug
```

### MSTest (Microsoft.Testing.Platform)

All four test projects enable `EnableMSTestRunner` (`OutputType=Exe`) and `global.json` selects `Microsoft.Testing.Platform`. Run the built test executables directly when local Windows security policies block parent-child IPC (`testhost.exe` `OpenProcess` or `dotnet test` named-pipe handshake):

```powershell
dotnet build "tests/Kitopia.Tests.Core/Kitopia.Tests.Core.csproj" -c Debug
./tests/Kitopia.Tests.Core/bin/Debug/net10.0/Kitopia.Tests.Core.exe --results-directory artifacts/test-results --report-trx
./tests/Kitopia.Tests.Architecture/bin/Debug/net10.0/Kitopia.Tests.Architecture.exe --results-directory artifacts/test-results --report-trx
./tests/Kitopia.Build.ReleaseTests/bin/Debug/net10.0/Kitopia.Build.ReleaseTests.exe --results-directory artifacts/test-results --report-trx
./tests/Kitopia.Tests.Desktop/bin/Debug/net10.0-windows10.0.19041.0/Kitopia.Tests.Desktop.exe --results-directory artifacts/test-results --report-trx --filter "TestCategory!=WindowsIntegration&TestCategory!=TranslationNetwork&TestCategory!=NPU&TestCategory!=Ffmpeg&TestCategory!=OpenVino&TestCategory!=ModelInference"
./tests/Kitopia.Tests.Desktop/bin/Debug/net10.0-windows10.0.19041.0/Kitopia.Tests.Desktop.exe --list-tests
./tests/Kitopia.Tests.Core/bin/Debug/net10.0/Kitopia.Tests.Core.exe --filter "FullyQualifiedName~KitopiaTest.DeviceCommunication.SharedProtocolFrameTests"
```

- Pass `--results-directory artifacts/test-results --report-trx` to store TRX outputs under `artifacts/test-results/`.
- If a Windows test apphost inherits `Low Mandatory Level` (check `icacls` on the `.exe`) and certificate import fails with access denied, compare the same build through the installed .NET host, e.g. `dotnet tests/Kitopia.Tests.Core/bin/Debug/net10.0/Kitopia.Tests.Core.dll --report-trx --results-directory artifacts/test-results/core-host`. Keep the same arguments and temporary directory. This runs the same MTP entry point without changing ACLs or certificate storage policy.
- BenchmarkDotNet suites live in `tests/Kitopia.Benchmarks/README.md`; interactive Windows/native probes live in `tests/Kitopia.Diagnostics/README.md`.
- For Windows memory comparisons, record whether each measured process loads `RTSSHooks64.dll` (RivaTuner Statistics Server), including after warm-up. Compare like-for-like runs within each group and report private commit separately from working set. Module presence alone does not prove a specific allocation; never subtract a fixed 51.16 MiB or count third-party allocations as client savings.
- Headless UI tests use `[DoNotParallelize]` and `await HeadlessTest.RunAsync(...)` from `tests/Kitopia.Tests.Desktop/HeadlessTest.cs`. One Avalonia session owns the assembly's UI thread; `PerTest` creates a fresh application and dispatcher for every dispatch. Do not start, dispose or nest sessions inside tests. Use the theme, approval or icon profile only when the test needs its platform overrides. Return or await all asynchronous UI work before leaving the callback.
- Close windows and release subscriptions, registrations and temporary files inside the callback. The shared runner restores the service provider, configuration dictionary reference and language even if window cleanup fails; it does not roll back mutations inside existing objects. Native window tests using `UsePlatformDetect()` are not headless tests.
- Single-test runs still build a large dependency graph.
- Relevant test areas include `Search/`, `Indexing/`, `CustomScenario/`, `DeviceCommunication/`, `src/Mobile/`, `Services/` and `Architecture/`.
- Run architecture tests when changing project references, feature ownership, shared UI or SDK contracts.
- Scale behavioral coverage to the risk. Documentation-only edits need link/path/content checks rather than a full application build.
- Existing build warnings are not globally treated as errors. For a warning audit use `--no-incremental` and check each target separately. The .NET 10 Android workload emits `XA1040` for the experimental CoreCLR runtime in Debug. Keep that diagnostic visible; `AndroidRuntimeConfigurationTests` requires non-Mono Debug and NativeAOT Release. A Debug build does not validate a release APK.

### SDK and scenario compatibility

Run `pwsh -File scripts/test-plugin-sdk-compatibility.ps1` with PowerShell 7.4+, both historical SDK commits and the required packages (including `Microsoft.DotNet.ApiCompat.Tool` 10.0.100) cached. CI passes `-AllowDownload`. ApiCompat checks the `ce30283` public surface, detects the known `b191337` notification break as a negative control, then the host loader runs a plugin built against `ce30283`. The script also packs two local SDK versions and checks incremental build and publish manifests for a NuGet consumer, without rewriting its source. Check the generated project version and entry assembly, SDK range, optional and required dependencies, legacy guard and node IDs/aliases together. Negative cases cover missing and conflicting IDs, invalid method declarations and conflicting template fields. This is not exhaustive coverage of all external libraries or native RIDs. `ScenarioDependencyTests` reads `Fixtures/Scenario-1.9.0.json` produced by Kitopia `241f6df` with `host.search-apps`; do not regenerate it with the current serializer.

For rollout, apply the KitopiaWebAPI `PluginArtifactCompatibility` migration before serving new summaries. The consistency worker verifies size and SHA-256 before reading stored ZIP manifests in bounded batches; unauditable historical snapshots remain unknown. Check `compatibilityByPlatform` for each RID before publishing. The official plugin preflight predicts the SDK range from the SDK project before restore. An unknown or changed SDK range on an existing official plugin version blocks the publish check: verify the backfill or bump the plugin version. Before packaging, `StampPublishedManifestPlatforms` checks the generated range against this prediction for both bundled and standalone plugins. Deploy the API with scenario v3 and `scenarioNodes` support before enabling new uploads; older readers cannot import those files. Check both missing and empty node catalogues in staging. A missing scenario node summary is not eligible for automatic recommendation. Exercise an incompatible signed download, offline save, repair preview cancellation and confirmed repair with rollback before rollout. Rolling eviction protects the last published release per RID and known contract range. Automatic selection excludes explicit unknown summaries; old servers without this field retain RID-only fallback. An explicit selection still goes through signed download verification and local discovery.

### Format and Analysis

```powershell
dotnet format "Kitopia.sln" --verify-no-changes
```

Use `--include` to limit formatting to touched files when applying changes. There is no dedicated format target in the Fallout pipeline.

### Fallout Targets and Side Effects

Use `./build/build.cmd --help` to inspect targets. Shell equivalents are `./build/build.ps1` and `./build/build.sh`.

| Target | Behavior |
| --- | --- |
| `RestoreWindows` | Initializes submodules and restores desktop/plugin projects. |
| `RestoreAndroid` | Restores the Android host. |
| `Restore` | Runs both restore targets; requires mobile prerequisites. |
| `BundleFfmpeg --ffmpeg-runtime win-x64` | Prepares the Windows FFmpeg bundle; `win-arm64` is also supported. |
| `PackWindowsX64`, `PackWindowsArm64`, `PackWindows` | Publishes desktop/plugin output, creates ZIPs and uploads release assets. |
| `StageWindows --windows-runtime win-x64` (or `win-arm64`) | Builds one desktop ZIP and Rust installer without uploading. Initialize submodules first. |
| `StageAndroid` | Builds one signed NativeAOT APK for ARM64 and x64 without uploading. |
| `PublishStagedRelease` | Checks all five inputs in `artifacts/release` before creating a draft, signing and publishing; requires release credentials. |
| `PublishPlugins` | Initializes only the plugin SDK, then checks ONNX and asset plugin versions. Only plugins needing an upload are restored and published. |
| `PackAndroidX64`, `PackAndroidArm64`, `PackAndroid` | The first two upload individual APKs to a draft. `PackAndroid` builds and uploads the universal APK used by `Clean`. |
| `PackInstallerX64`, `PackInstallerArm64`, `PackInstaller` | Prepares archives, invokes the Rust release script and uploads installers. |
| `PackOnnxRuntimeCpu`, `PackOnnxRuntimeGpuWin`, `PackOnnxRuntimeOpenVino`, `PackOnnxPlugins` | Publishes ONNX plugin packages to the configured plugin API; requires API keys. |
| `PackFfmpegPlugin`, `PackSemanticSearchPlugin`, `PackAssetPlugins` | Publishes FFmpeg and semantic-search ZIPs separately to the plugin API; requires their own API keys. |
| `LocalTest` | Publishes Windows x64, publishes ONNX and asset plugins and builds an installer. This is not a unit-test target. |
| `Clean` | Full Windows, ONNX/asset plugin, Android and installer packaging/publishing dependency chain. This is not a cleanup command. |
| `CompileWindowsX64`, `BuildNativeInstaller` | Compatibility aliases for `PackWindowsX64` and `PackInstallerX64`; not standalone local compile commands. |

The `Build and release` workflow (`.github/workflows/continuous.yml`) serializes default-branch release runs, not individual platforms. Keep the workflow path stable to preserve the release sequence from `github.run_number`. A `test` job runs Core, Architecture and ReleaseTests in parallel with a 3-shard `test-desktop` matrix (`search-indexing`, `services-mobile`, `ui-scenario`) running offline Desktop tests before `windows`, `android` and `plugins` proceed. Both test jobs scope NuGet cache keys to their transitive `.csproj` graphs, split restore/save so caches persist even on failure (only the `search-indexing` desktop shard saves on miss to avoid concurrent uploads), and upload TRX files with `if: always()`. Offline desktop CI excludes `WindowsIntegration`, `TranslationNetwork`, `NPU`, `Ffmpeg`, `OpenVino` and `ModelInference` (real 271 MB Q4 EmbeddingGemma2 multi-image/long-document CPU inference); run `ModelInference` locally with `--filter "TestCategory=ModelInference"` when changing model assets or `EmbeddingGemma*` code. A tag check skips client builds for published versions. Windows x64 and ARM64 run as separate matrix jobs with only the public release root. Only the Android job installs and caches the Android workload; the other jobs require neither the Android SDK nor the NDK. The plugin job uses its own API keys and version checks even when the client tag exists. After all jobs succeed, the release job downloads the staged artifacts and calls `PublishStagedRelease` to recreate the legacy x64 alias, sign both installer manifests and publish. `KITOPIA_WINDOWS_RUNNER` selects the final signing runner. No client signing key is passed to build jobs.

`StageAndroid` and `PackAndroid` run `SignAndroidPackage` with isolated build intermediates and no single RID, using the .NET 10 Android SDK's default `android-arm64;android-x64`. The Android project sets `UseDefaultPublishRuntimeIdentifier=false` because workload 36.1.2 otherwise appends the host RID (e.g. `win-x64`) and fails with `XA0035`. Do not use the generic `Publish` target for this package: the NativeAOT post-publish step expects a single RID-less `.so` even though the SDK built one per ABI. `Kitopia.Mobile_android-universal.apk` must contain the NativeAOT application library for both `arm64-v8a` and `x86_64`; it does not support 32-bit devices. The staged release checks both again after download.

GitHub release targets share the `CreateReleaseAsync` draft preparation step, which requires `GitHubToken` and prepares a draft at the current commit. `BuildReleaseNotesAsync` reads `release-notes/<version>.md` (matching the normalized `KitopiaVersion`, e.g. `release-notes/1.8.1.md`) first and falls back to filtered user-facing commit subjects (skipping `*`, `chore`, `ci`, `test`/`tests`, `docs`, `style`, `build`, `revert`, `Revert `, and `Merge ` commits) when the file is absent. `PublishStagedRelease` and the all-in-one `Clean` target publish only after checking all eight assets, GitHub SHA-256 digests, the legacy x64 alias and both signed installer manifests. The release is marked as a prerelease only when its NuGet version has a prerelease label, such as `-beta.1` or `-rc.1`. Set `KitopiaVersion` in `KitopiaVersion.props` to a valid NuGet version, for example `1.7.0-rc.1`, not `1.7.0.rc1`. With SDK 10.0.404, the invalid dotted suffix reproduces `MSB4181: RestoreTask returned false but did not log an error` during desktop restore; check the version format before changing feeds or clearing caches. An existing tag causes those release package targets to be skipped.

The default entrypoint selects `Clean` when a GitHub token is supplied and `LocalTest` otherwise. Standalone plugin publication uses configured API keys and defaults to a local API for local runs. Treat default/package targets as publishing workflows; use `dotnet build` and the built MTP test executables for ordinary verification.

### Signed downloads

A failed run may leave a draft. Check its ID and commit, the public release and tag, and whether another build is running. If publication succeeded, verify it before retrying. Otherwise discard only the confirmed abandoned draft before rerunning the same commit. Plugin API uploads have a separate lifecycle. Build and run `./tests/Kitopia.Build.ReleaseTests/bin/Debug/net10.0/Kitopia.Build.ReleaseTests.exe` for the offline GitHub simulation.

See [offline initialization and renewal](../../tools/ReleaseCertificates/README.md) and [HTTPS deployment checks](../../tools/VerifyDeployment/README.md). The backend repository contains `deploy/1panel/README.md` for Compose and existing Nginx installations.

Use .NET 10 with `MLDsa.IsSupported` for issuance, publishing and KitopiaWebAPI (on Linux use OpenSSL 3.5 or newer). Only desktop verification falls back to Bouncy Castle when native ML-DSA is unavailable. Failed signatures are final. `build` and `tools/ReleaseCertificates` compile the desktop `Services/Downloads/ArtifactProtocol.cs` directly. Keep the wire format in sync with KitopiaWebAPI's `KitopiaWeb/Downloads/ArtifactProtocol.cs`.

Desktop builds (including Rider Debug) embed the public `src/Kitopia.Desktop.Features/Assets/KitopiaRoot.der` by default. For staging, set `KITOPIA_RELEASE_ROOT` to an absolute public DER path in the **build** environment, rebuild and restart the app. A missing override file fails the build. Keep private keys outside the repository. When rotating the production root, coordinate the bundled certificate with the release environment and the client upgrade plan.

1. In an offline, access-controlled directory outside the checkout, use the built `ReleaseCertificates` tool with `root <prefix>` and `issue <rootPrefix> <client|plugin|scenario|log> <prefix>` for each purpose. Output is DER (`.der`) and encrypted PKCS#8 (`.p8`). Supply `KITOPIA_ROOT_PASSWORD` and a different `KITOPIA_SIGNER_PASSWORD` for each signer (at least 16 characters). Keep the ML-DSA-87 root key offline. Distribute only the relevant ML-DSA-65 signing pair to each signer.
2. Run `policy <rootPrefix> <policy.json> <signed.json>` offline. Supply camelCase `version` (positive and increasing), `issuedAt` and `expiresAt` (UTC, at most 366 days apart), `revokedCertificates` (SHA-256 DER fingerprints), `revokedArtifacts` (GUIDs) and `minimumClientSequence` (nonnegative). Use empty arrays initially. Replace the signed policy atomically before expiry and after revocations. Renew leaf certificates before expiry and release replacements for affected artifacts.
3. For release automation, set `KITOPIA_RELEASE_ROOT` to the absolute public root DER path before building the desktop app. `CreateRelease` also requires `KITOPIA_RELEASE_POLICY`, `KITOPIA_CLIENT_CERT`, `KITOPIA_CLIENT_KEY` (file paths), `KITOPIA_SIGNER_PASSWORD` and increasing `KITOPIA_RELEASE_SEQUENCE`. It preflights signing before creating a tag. The installer target uploads `<installer>.manifest.json` after the matching EXE. The default-branch workflow uses the `release` environment. Restrict its deployment branches and reviewers, supply the four files as base64 secrets named after the path variables with `_BASE64` appended, and supply `KITOPIA_SIGNER_PASSWORD` separately. Sequence comes from `github.run_number`. Set the repository variable `KITOPIA_WINDOWS_RUNNER` to a compatible Windows runner label if the default runner lacks ML-DSA.
4. Apply the `SignedDownloads` and `PublicationLog` migrations to KitopiaWebAPI. Configure `Downloads__RootCertificate` and `Downloads__TrustPolicy` with the same public root and signed policy paths. For each of `plugin`, `scenario` and `log`, set `Downloads__<kind>__Certificate`, `Downloads__<kind>__PrivateKey` (mounted file paths) and `Downloads__<kind>__Password`. The server signs eligible market revisions on first manifest request. Keep the client signing key off the API host.
5. Import via the admin download page or set `Downloads__SyncEnabled=true` for startup and 30-minute sync. Each channel and architecture retains one installer by default (`Downloads__RetentionCount=1`). The legacy list only advertises versions with both Windows installers. Once a channel has both architectures, the API verifies and promotes each new pair together. A missing or invalid package leaves the previous pair in place. An initial single-architecture import is available through its RID-specific endpoint only. Verify both stable RIDs at `/api/v1/download/client/latest?rid=win-x64` and `win-arm64`, then check the website, Range requests and a desktop handoff. Only then route `update.kitopia.top` to the API's legacy release list and asset paths. Keep the previous proxy available until these checks pass. Unsigned GitHub releases cannot seed the new API. Post-release display-only release notes overrides live outside the signed envelope at `GET /api/v1/download/client/release-notes?version=<ver>&lang=<bcp47>` (managed via `/api/v1/admin/download/release-notes`); clients treat them strictly as untrusted display Markdown and fall back to the signed `ArtifactManifest.ReleaseNotes` when absent or unreachable.

### Asset plugin publication

`Clean` and `LocalTest` publish `kitopiaffmpeg` and `kitopiasemanticsearch` independently through the same version check, archive creation and upload API as ONNX plugins. `PackAssetPlugins` publishes both; `PackFfmpegPlugin` and `PackSemanticSearchPlugin` publish just one. Already-published versions are skipped; bump each plugin project and manifest together to release an update. These versions are independent of the desktop version.

GitHub Actions reads `PLUGINAPIKEYFFMPEG` and `PLUGINAPIKEYSEMANTICSEARCH` secrets into `PluginApiKeyFfmpeg` and `PluginApiKeySemanticSearch`. Register both plugins on the server before publishing. Server upload/storage quotas remain an administrator setting, including the larger model package and retained revisions.

Windows desktop ZIPs and installers include KitopiaEx and the CPU backend; FFmpeg and semantic models are installed from the plugin market. The plugin market and host target six concrete RIDs (`win-x64`, `win-arm64`, `osx-x64`, `osx-arm64`, `linux-x64`, `linux-arm64`): FFmpeg publishes separate `win-x64` and `win-arm64` archives with the matching `tools/ffmpeg` native binaries, while cross-platform pure-managed `KitopiaSemanticSearch` publishes a single `any` archive registered for all six targets and stamps `SupportedPlatforms` in its packaged manifest. `Build.PublishStandalonePlugin` is the shared publication entry point; `Build.UploadPluginArchive` enables `rollingUpdate=true` by default so uploads evict older versions (never other platform artifacts of the same version) when storage quota is tight; `Build.AssetPlugins.cs` supplies FFmpeg bundle preparation and `PublishPlugin` stamps output `manifest.json` `SupportedPlatforms` without duplicating upload logic.

### Companion Store package version

`src/Kitopia.StoreCompanionPacking/Kitopia.StoreCompanionPacking.wapproj` selects `Package.debug.appxmanifest` for Debug and `Package.appxmanifest` for Release and other configurations. Set `Identity/@Version` in the release manifest when publishing a Companion update; editing only the debug manifest does not change the Store package version. Use the four-part MSIX version (for example `1.2.0.0`). This version is independent of the desktop client's `KitopiaVersion.props`; `AppxAutoIncrementPackageRevision` is currently disabled.

Each configuration must evaluate to exactly one `AppxManifest` item. Do not add an unconditional manifest include alongside the existing conditional entries: signing tasks such as `GenerateDisposableSigningCertificate` accept a single manifest, and duplicate entries fail even when they name the same file.

### Rust Installer

`Build.CreateInstallerArchives` reads a finished Windows publish directory directly. Keep that directory unchanged until `plugins.zip`, `Ocr.zip` and `App.zip` are complete. The first two contain the contents of their respective directories, which must not also appear at the root of `App.zip`. Check the layout with `InstallerArchiveTests` without running a publishing target. The Rust build streams these stored archives through Zstandard and the standalone uninstaller through gzip. Both crates share `src/package_target.rs` and `src/restart_manager.rs`; uninstall deletion checks remain in the uninstaller.

The Rust installer streams TAR entries and drains the decoder to validate the trailer. ZIP requires random access, so it decodes one archive at a time to an exclusive delete-on-close file in a private temporary directory. Allow temporary disk space for the largest decoded ZIP in addition to the installed files. Test corrupt trailers and temporary-file cleanup with `cargo test`; do not launch a real installation for these checks.

Run inside `installer/ModernInstallerR/`:

```powershell
cargo build --bin modern_installer_r
cargo build --release --bin modern_installer_r
cargo test
cargo fmt --all -- --check
cargo clippy --all-targets --all-features -- -D warnings
```

The uninstaller is a separate crate. Check it from its own directory or use `--manifest-path modern_uninstaller_r/Cargo.toml`. For prepared installer inputs, `scripts/build_release.ps1 -Target x86_64-pc-windows-msvc` also supports `aarch64-pc-windows-msvc`; consult the script before changing packaging.

`build/Build.Installer.cs` stages `Icon.png`, the icon pairs and the required `ApplicationUUID` from `build/InstallerAssets/`. Keep Kitopia's UUID file unchanged across releases: it identifies existing installations, and the generic installer supplies no default. Each `resources.rc` embeds the corresponding ICO for Explorer. Check that both the installer and uninstaller home pages show the ordinary `Icon.png` without an installation or removal badge and without stretching. The executables, title bars and completion pages keep their distinct icons: a down arrow for `dist/<target>/ModernInstaller.exe` and an up arrow for `ModernInstaller.Uninstaller.exe`. In PowerShell 7.3+ on Windows, `[System.Drawing.Icon]::ExtractIcon($absoluteExePath, 0, 32)` must return a non-null icon for each file. Open the GUI without `--silent`, verify the product name and 安装程序/卸载程序 in the title, and close without starting installation or removal. A fresh install should show the incoming version; an update should show both versions.

Installer update eligibility is shared by GUI and silent installation through `installer/ModernInstallerR/src/version.rs` and `installer_engine::validate_install`. It accepts legacy numeric versions (including four-part versions) and NuGet prerelease labels such as `1.7.0-rc.1`; labels compare case-insensitively, numeric label components compare numerically, and build metadata does not affect precedence. A release sorts after its prereleases. Do not revert to numeric-only parsing: an unrecognized incoming version is not considered an update and causes an existing non-empty install directory to be rejected. Run `cargo test --lib` in the installer submodule for the version and occupied-directory upgrade regressions.
