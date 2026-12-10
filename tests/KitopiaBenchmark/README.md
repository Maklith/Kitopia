# WGC benchmarks

## Screenshot memory

Run each command from the repository root in a fresh process on an interactive Windows desktop. Use the same monitor layout, resolution, HDR state, and GPU driver for before/after comparisons.

```powershell
# Normal screenshot capture, every monitor, then dispose each result Mat.
dotnet run --project tests/KitopiaBenchmark/KitopiaBenchmark.csproj -c Debug -- wgc-capture-memory 20 3 -1

# Same test on monitor 0, with an explicit GC and finalizer drain after each capture.
dotnet run --project tests/KitopiaBenchmark/KitopiaBenchmark.csproj -c Debug -- wgc-capture-memory 20 3 0 false true

# Monitor 0, acquire a WGC frame and release it without color conversion.
dotnet run --project tests/KitopiaBenchmark/KitopiaBenchmark.csproj -c Debug -- wgc-capture-memory 20 3 0 true

# Monitor 0, allocate the WGC frame pool without starting a capture session.
dotnet run --project tests/KitopiaBenchmark/KitopiaBenchmark.csproj -c Debug -- wgc-capture-memory 20 3 0 false false true
```

Use `0` instead of `-1` in the first command for direct comparisons with the single-monitor diagnostics. The first three arguments are rounds, seconds to settle, and monitor index (`-1` selects all monitors). `MEMORY Round=0` is the baseline. Later `MEMORY` lines follow result disposal and the same settling interval. Compare the trend after the first few rounds in `PrivateBytes` and `ManagedBytes` (estimated managed allocations). `WorkingSetBytes` also reflects Windows residency decisions. Repeat suspect runs and increase the settling interval if release appears delayed. A forced GC run helps identify resources waiting for finalization. Use the ordinary run to measure production behavior.

To narrow down a capture-only increase, pass a stage as the eighth argument, for example `wgc-capture-memory 20 3 0 false false false false OpenSourceTexture`. Run the stages in separate processes, in order: `CaptureFrame`, `OpenSourceTexture`, `InitializeConverter`, `CopySourceTexture`, `DispatchShader`, `ReadBack`, `Complete`. `ReadBack` maps and unmaps the staging texture. `Complete` also copies the pixels into the result `Mat`.

For graphics allocations, record the probe PID's GPU dedicated and shared usage with Windows GPU Process Memory counters. To inspect live D3D11 objects, append a seventh argument `true` after the three mode flags on a separate run with the D3D11 debug layer installed. For application-level measurement, repeat the same screenshot shortcut and Esc sequence in Kitopia, then measure copying and annotation in separate runs. If the application grows while the capture-only process stabilizes, compare managed heap snapshots and native or GPU allocation traces for the screenshot window and its consumers.

## Recording

Run the shader-only D3D11 validation without WGC capture permissions:

```powershell
dotnet run --project tests/KitopiaBenchmark/KitopiaBenchmark.csproj -c Debug -- color-shader
```

It compiles the production compute shader, runs synthetic SDR and HDR textures through it, and checks output BGRA values.

Run the production shader-to-NVENC path on synthetic D3D11 frames without WGC capture permissions:

```powershell
dotnet run --project tests/KitopiaBenchmark/KitopiaBenchmark.csproj -c Debug -- nvenc-d3d11 artifacts/ffmpeg/win-x64/tools/ffmpeg
```

The probe feeds 120 D3D11 frames through the production shader and recording encoder, requires NVENC (no CPU fallback), remuxes the H.264 bitstream, and validates codec, dimensions, frame rate, and frame count with `ffprobe`. It removes the temporary MP4 after validation.


Run from the repository root on an interactive Windows desktop:

```powershell
dotnet run --project tests/KitopiaBenchmark/KitopiaBenchmark.csproj -c Debug -- wgc-recording 8 30 artifacts/verification/wgc-recording-benchmark/run.mp4 artifacts/ffmpeg/win-x64/tools/ffmpeg
```

Arguments are duration in seconds (3-60), target FPS (15, 30, or 60), a new output MP4 path, and the FFmpeg tools directory. The output path must not already exist. The default FFmpeg directory is `artifacts/ffmpeg/win-x64/tools/ffmpeg`.

The probe creates a visible, full-screen animated window on the first enumerated display and captures that window through WGC's `CreateForWindow` path. Capturing the monitor directly was denied by this session (`E_ACCESSDENIED`), so the benchmark explicitly does not claim to measure WGC's `CreateForMonitor` path. The window target matches the display dimensions and continuously changes to exercise the compositor and capture pipeline. It applies the production FPS limiter and writes through the production D3D11 shader-to-NVENC path, requiring NVENC rather than falling back to CPU encoding. The JSON report separates WGC callback cadence, FPS-limited frame count, GPU-to-NVENC callback submission time, encoder finalization time, and ffprobe output metadata. The callback submission timing includes D3D11 frame allocation, GPU color conversion, and the synchronous FFmpeg encoder submission; it does not claim to isolate shader time or GPU readback (there is no readback on this path).

Run while the desktop is otherwise idle. The animated window is deliberately visible to ensure the compositor continuously produces changing frames. This benchmark measures video without system audio or microphone capture; audio and muxing are outside its scope. It requires a real interactive Windows session, WGC support, and an FFmpeg tools bundle containing `ffmpeg.exe` and `ffprobe.exe`.
