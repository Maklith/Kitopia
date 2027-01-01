using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kitopia.Desktop.Platform.Windows.ScreenCapture;
using PluginCore.Media;
using Silk.NET.Core.Contexts;
using Silk.NET.Core.Native;
using Silk.NET.Direct3D11;
using Silk.NET.DXGI;
using D3D11Device = Silk.NET.Direct3D11.ID3D11Device;
using D3D11DeviceContext = Silk.NET.Direct3D11.ID3D11DeviceContext;
using D3D11Resource = Silk.NET.Direct3D11.ID3D11Resource;
using D3D11RenderTargetView = Silk.NET.Direct3D11.ID3D11RenderTargetView;
using D3D11Texture2D = Silk.NET.Direct3D11.ID3D11Texture2D;
using FFmpegApi = FFmpeg.AutoGen.ffmpeg;

namespace KitopiaBenchmark;

internal static class NvencD3D11Probe
{
    private const int Width = 641;
    private const int Height = 361;
    private const int FrameCount = 120;

    public static async Task RunAsync(string? ffmpegDirectory)
    {
        ffmpegDirectory ??= Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
            "..", "..", "..", "..", "..", "artifacts", "ffmpeg", "win-x64", "tools", "ffmpeg"));
        var ffmpeg = new Ffmpeg(ffmpegDirectory);
        Console.WriteLine($"FFmpeg {ffmpeg.Version} from {ffmpegDirectory}");
        var outputDirectory = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
            "..", "..", "..", "..", "..", "artifacts", "verification", "nvenc-d3d11"));
        Directory.CreateDirectory(outputDirectory);
        var output = Path.Combine(outputDirectory, $"kitopia-nvenc-d3d11-{Guid.NewGuid():N}.mp4");
        try
        {
            var elapsed = Encode(ffmpeg, output);
            var details = await ProbeOutputAsync(ffmpeg.ToolDirectory, output);
            Console.WriteLine($"PASS: shader-to-NVENC encoded {FrameCount} D3D11 frames in {elapsed:F3}s; {details}");
        }
        finally
        {
            if (File.Exists(output)) File.Delete(output);
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_nvenc")]
    private static extern ref ScreenRecordingNvencEncoder? Nvenc(ScreenRecordingEncoder encoder);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_framesRef")]
    private static extern unsafe ref FFmpeg.AutoGen.AVBufferRef* FramesRef(ScreenRecordingNvencEncoder encoder);

    private static unsafe double Encode(Ffmpeg ffmpeg, string output)
    {
        using var d3d11 = new D3D11(new DefaultNativeContext("d3d11"));
        ComPtr<D3D11Device> device = default;
        ComPtr<D3D11DeviceContext> context = default;
        var featureLevel = D3DFeatureLevel.Level110;
        Marshal.ThrowExceptionForHR(d3d11.CreateDevice(null, D3DDriverType.Hardware,
            IntPtr.Zero, (uint)CreateDeviceFlag.BgraSupport, &featureLevel, 1,
            D3D11.SdkVersion, device.GetAddressOf(), null, context.GetAddressOf()));

        var description = new Texture2DDesc
        {
            BindFlags = (uint)(BindFlag.RenderTarget | BindFlag.ShaderResource),
            Format = Format.FormatR8G8B8A8Unorm,
            Width = Width,
            Height = Height,
            MipLevels = 1,
            ArraySize = 1,
            SampleDesc = { Count = 1, Quality = 0 },
            Usage = Usage.Default
        };
        ComPtr<D3D11Texture2D> sourceTexture = default;
        Marshal.ThrowExceptionForHR(device.CreateTexture2D(&description, null, ref sourceTexture));
        try
        {
            sourceTexture.QueryInterface(out ComPtr<D3D11Resource> source);
            using (source)
            using (var converter = new D3D11ColorConverter(device, context, Width, Height,
                       Format.FormatR8G8B8A8Unorm, false, null, 1f, 0, 0, Width, Height))
            using (var renderTarget = CreateRenderTarget(device, source))
            {
                var encoder = new ScreenRecordingEncoder(ffmpeg, output, "libopenh264", "mp4",
                    30, 8, Width, Height, null);
                FFmpeg.AutoGen.AVBufferRef* pool = null;
                try
                {
                    var started = Stopwatch.GetTimestamp();
                    var color = stackalloc float[4];
                    for (var index = 0; index < FrameCount; index++)
                    {
                        color[0] = index / (float)FrameCount;
                        color[1] = 0.25f;
                        color[2] = 0.75f;
                        color[3] = 1f;
                        context.Handle->ClearRenderTargetView(renderTarget.Handle, color);
                        converter.CopySource(source);
                        encoder.WriteFrame(converter, CancellationToken.None);
                        if (index == 0 && !encoder.UsedNvenc)
                        {
                            var failure = encoder.NvencFailure ?? "No NVENC initialization error was recorded.";
                            throw new InvalidOperationException($"The production encoder fell back instead of using NVENC: {failure}");
                        }
                    }
                    encoder.WriteRepeatedFrame(CancellationToken.None);
                    // Keep one probe-owned reference across FinishAsync, which releases the encoder and its frames.
                    pool = FFmpegApi.av_buffer_ref(FramesRef(Nvenc(encoder)!));
                    if (pool == null) throw new InvalidOperationException("Could not retain the NVENC frame pool for verification.");
                    encoder.FinishAsync(CancellationToken.None).GetAwaiter().GetResult();
                    var elapsed = Stopwatch.GetElapsedTime(started).TotalSeconds;
                    if (!encoder.UsedNvenc)
                        throw new InvalidOperationException("The production encoder did not retain its NVENC path.");
                    var references = FFmpegApi.av_buffer_get_ref_count(pool);
                    if (references != 1)
                        throw new InvalidOperationException($"Expected only the probe's frame pool reference, found {references}.");
                    return elapsed;
                }
                finally
                {
                    if (pool != null) FFmpegApi.av_buffer_unref(&pool);
                    encoder.DisposeAsync().AsTask().GetAwaiter().GetResult();
                }
            }
        }
        finally
        {
            sourceTexture.Dispose();
            context.Dispose();
            device.Dispose();
        }
    }

    private static unsafe ComPtr<D3D11RenderTargetView> CreateRenderTarget(ComPtr<D3D11Device> device,
        ComPtr<D3D11Resource> resource)
    {
        ComPtr<D3D11RenderTargetView> view = default;
        Marshal.ThrowExceptionForHR(device.CreateRenderTargetView(resource, (RenderTargetViewDesc*)null,
            view.GetAddressOf()));
        return view;
    }

    private static async Task<string> ProbeOutputAsync(string ffmpegDirectory, string path)
    {
        var start = new ProcessStartInfo(Path.Combine(ffmpegDirectory, "ffprobe.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in new[]
                 {
                     "-v", "error", "-select_streams", "v:0", "-show_entries",
                     "stream=codec_name,width,height,avg_frame_rate,nb_frames", "-of", "default=noprint_wrappers=1", path
                 })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Unable to start ffprobe.");
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorsTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var output = await outputTask;
        var errors = await errorsTask;
        if (process.ExitCode != 0 || !output.Contains("codec_name=h264", StringComparison.Ordinal) ||
            !output.Contains($"width={((Width + 1) & ~1)}", StringComparison.Ordinal) ||
            !output.Contains($"height={((Height + 1) & ~1)}", StringComparison.Ordinal) ||
            !output.Contains($"nb_frames={FrameCount + 1}", StringComparison.Ordinal))
            throw new InvalidDataException($"NVENC output validation failed: {output}{Environment.NewLine}{errors}");
        return output.Trim().Replace(Environment.NewLine, ", ");
    }
}
