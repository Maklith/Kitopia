# Kitopia Diagnostics

Interactive Windows/native diagnostic probes separated from BenchmarkDotNet micro-benchmarks (`tests/Kitopia.Benchmarks/`).

List commands:

```powershell
dotnet run --project tests/Kitopia.Diagnostics/Kitopia.Diagnostics.csproj -c Debug -- --help
```

## Search latency

```powershell
dotnet run --project tests/Kitopia.Diagnostics/Kitopia.Diagnostics.csproj -c Release -- search-latency
dotnet run --project tests/Kitopia.Diagnostics/Kitopia.Diagnostics.csproj -c Release -- search-latency --windows
```

Measures `IndexService.SearchPinyin` with an isolated temporary database (`cold` sample after resetting the in-memory snapshot plus warm p50/p95/max and allocations across 0/10,000/100,000 managed paths). Add `--windows` to also time read-only window enumeration.

## OCR native memory

```powershell
dotnet run --project tests/Kitopia.Diagnostics/Kitopia.Diagnostics.csproj -c Release -- ocr-native-memory
dotnet run --project tests/Kitopia.Diagnostics/Kitopia.Diagnostics.csproj -c Release -- ocr-native-memory --no-arena
```

Measures ONNX Runtime CPU native memory retention across dynamic PP-OCRv6 detector input shapes. Run each arena mode in a separate process. Optionally pass an explicit detector `.onnx` path.

## Screenshot memory

Run each command from the repository root in a fresh process on an interactive Windows desktop. Use the same monitor layout, resolution, HDR state, and GPU driver for before/after comparisons.

```powershell
# Normal screenshot capture, every monitor, then dispose each result Mat.
dotnet run --project tests/Kitopia.Diagnostics/Kitopia.Diagnostics.csproj -c Debug -- wgc-capture-memory 20 3 -1

# Same test on monitor 0, with an explicit GC and finalizer drain after each capture.
dotnet run --project tests/Kitopia.Diagnostics/Kitopia.Diagnostics.csproj -c Debug -- wgc-capture-memory 20 3 0 false true

# Monitor 0, acquire a WGC frame and release it without color conversion.
dotnet run --project tests/Kitopia.Diagnostics/Kitopia.Diagnostics.csproj -c Debug -- wgc-capture-memory 20 3 0 true

# Monitor 0, allocate the WGC frame pool without starting a capture session.
dotnet run --project tests/Kitopia.Diagnostics/Kitopia.Diagnostics.csproj -c Debug -- wgc-capture-memory 20 3 0 false false true
```

The first three arguments are rounds, seconds to settle, and monitor index (`-1` selects all monitors). Use `wgc-capture-memory 3 1 0 false false false true` with the D3D debug layer installed to inspect remaining device references and live textures after release. Append a stage name as the eighth argument (`CaptureFrame`, `OpenSourceTexture`, `InitializeConverter`, `CopySourceTexture`, `DispatchShader`, `ReadBack`, `Complete`) to isolate growth. Intermediate shader stages exercise the converter, not the one-shot SDR fast path.

The probe returns and disposes SDK images; it does not open a selection window. To assess cancelation in the client, compare private bytes and working set before the first capture, while the selection is open, after Esc and after a fixed idle interval. Check the actual display pixel size in both processes (DPI awareness may differ). Separate first-use costs from repeated captures, and keep forced collections for a separate reachability check.

## Recording

Validate screenshot BGRA cropping, padded preview rows, multi-band SDR/HDR pixel equality, bounded HDR output and staging textures, and full-height recording textures on synthetic D3D11 inputs without WGC permissions:

```powershell
dotnet run --project tests/Kitopia.Diagnostics/Kitopia.Diagnostics.csproj -c Debug -- color-shader
```

Validate the production shader-to-NVENC path on 120 synthetic D3D11 frames:

```powershell
dotnet run --project tests/Kitopia.Diagnostics/Kitopia.Diagnostics.csproj -c Debug -- nvenc-d3d11 artifacts/ffmpeg/win-x64/tools/ffmpeg
```

Measure live WGC `CreateForWindow` capture through the production D3D11 shader-to-NVENC path on an interactive Windows desktop:

```powershell
dotnet run --project tests/Kitopia.Diagnostics/Kitopia.Diagnostics.csproj -c Debug -- wgc-recording 8 30 artifacts/verification/wgc-recording-benchmark/run.mp4 artifacts/ffmpeg/win-x64/tools/ffmpeg
```

Arguments are duration in seconds (3-60), target FPS (15, 30, or 60), a new output MP4 path, and the FFmpeg tools directory. The probe captures only its pattern window and uses the production encoder's clock-based frame slots and stop-time padding. Compare paint events, WGC callbacks, accepted captures, gap repeats and final repeats separately; encoder input FPS includes repeats. Submit timing includes catch-up work for each accepted callback. Check the decoded frame count and duration from ffprobe, not just the container rate. The probe does not exercise recording controls or audio.
