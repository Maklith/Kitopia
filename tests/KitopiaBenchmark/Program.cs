using BenchmarkDotNet.Running;

namespace KitopiaBenchmark;

internal class Program
{
    private static async Task Main(string[] args)
    {
        if (args.FirstOrDefault()?.Equals("color-shader", StringComparison.OrdinalIgnoreCase) == true)
        {
            ColorShaderProbe.Run();
            return;
        }

        if (args.FirstOrDefault()?.Equals("nvenc-d3d11", StringComparison.OrdinalIgnoreCase) == true)
        {
            await NvencD3D11Probe.RunAsync(args.Skip(1).FirstOrDefault());
            return;
        }

        if (args.FirstOrDefault()?.Equals("wgc-capture-memory", StringComparison.OrdinalIgnoreCase) == true)
        {
            await WgcCaptureMemoryProbe.RunAsync(args.Skip(1).ToArray());
            return;
        }

        if (args.FirstOrDefault()?.Equals("wgc-recording", StringComparison.OrdinalIgnoreCase) == true)
        {
            await WgcRecordingProbe.RunAsync(args.Skip(1).ToArray());
            return;
        }

        if (args.FirstOrDefault()?.Equals("search-latency", StringComparison.OrdinalIgnoreCase) == true)
        {
            await SearchLatencyProbe.RunAsync(args.Skip(1).ToArray());
            return;
        }

        if (args.FirstOrDefault()?.Equals("ocr", StringComparison.OrdinalIgnoreCase) == true)
        {
            BenchmarkSwitcher.FromTypes([typeof(OcrPreprocessingBenchmark)]).Run(args.Skip(1).ToArray());
            return;
        }

        if (args.FirstOrDefault()?.Equals("ocr-dnn", StringComparison.OrdinalIgnoreCase) == true)
        {
            BenchmarkSwitcher.FromTypes([typeof(OcrDnnPreprocessingBenchmark)]).Run(args.Skip(1).ToArray());
            return;
        }

        if (args.FirstOrDefault()?.Equals("image-signature", StringComparison.OrdinalIgnoreCase) == true)
        {
            BenchmarkSwitcher.FromTypes([typeof(ImageSignatureBenchmark)]).Run(args.Skip(1).ToArray());
            return;
        }

        if (args.FirstOrDefault()?.Equals("search-index-memory", StringComparison.OrdinalIgnoreCase) == true)
        {
            BenchmarkSwitcher.FromTypes([typeof(OldVsNewMemory)]).Run(args.Skip(1).ToArray());
            return;
        }

        if (args.FirstOrDefault()?.Equals("ocr-native-memory", StringComparison.OrdinalIgnoreCase) == true)
        {
            OcrNativeMemoryProbe.Run(args.Skip(1).ToArray());
            return;
        }

        if (args.FirstOrDefault()?.Equals("bge-native-memory", StringComparison.OrdinalIgnoreCase) == true)
        {
            BgeNativeMemoryProbe.Run(args.Skip(1).ToArray());
            return;
        }

        if (args.FirstOrDefault()?.Equals("clip-native-memory", StringComparison.OrdinalIgnoreCase) == true)
        {
            ClipNativeMemoryProbe.Run(args.Skip(1).ToArray());
            return;
        }

        BenchmarkRunner.Run<DocumentTextExtractorBenchmark>();
    }
}
