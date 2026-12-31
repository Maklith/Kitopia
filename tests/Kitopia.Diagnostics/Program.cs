namespace KitopiaBenchmark;

internal static class Program
{
    private static readonly (string Name, string Summary, Func<string[], Task> RunAsync)[] Commands =
    [
        ("color-shader", "Validate D3D11 SDR/HDR color conversion compute shader.", _ =>
        {
            ColorShaderProbe.Run();
            return Task.CompletedTask;
        }),
        ("nvenc-d3d11", "Validate shader-to-NVENC encoding on synthetic D3D11 frames. Args: [ffmpegDir]",
            args => NvencD3D11Probe.RunAsync(args.FirstOrDefault())),
        ("wgc-capture-memory", "Measure WGC screenshot capture memory retention. Args: [rounds settleSec monitorIndex ...]",
            args => WgcCaptureMemoryProbe.RunAsync(args)),
        ("wgc-recording", "Measure WGC CreateForWindow recording to NVENC. Args: [durationSec fps outputMp4 ffmpegDir]",
            args => WgcRecordingProbe.RunAsync(args)),
        ("search-latency", "Measure SearchPinyin cold/warm latency on an isolated index database. Args: [--windows]",
            args => SearchLatencyProbe.RunAsync(args)),
        ("semantic-index", "Measure EG2 document preparation, image patches and SQLite vector replacement.",
            _ => SemanticIndexProbe.RunAsync()),
        ("ocr-native-memory", "Measure ONNX Runtime native retention for PP-OCRv6 detector. Args: [--no-arena] [modelPath]",
            args =>
            {
                OcrNativeMemoryProbe.Run(args);
                return Task.CompletedTask;
            })
    ];

    private static async Task Main(string[] args)
    {
        var commandName = args.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(commandName) ||
            commandName is "-h" or "--help" or "help")
        {
            PrintUsage();
            return;
        }

        var command = Commands.FirstOrDefault(item =>
            string.Equals(item.Name, commandName, StringComparison.OrdinalIgnoreCase));
        if (command.RunAsync is null)
        {
            Console.Error.WriteLine($"Unknown diagnostic command: {commandName}");
            PrintUsage();
            Environment.ExitCode = 1;
            return;
        }

        await command.RunAsync(args.Skip(1).ToArray());
    }

    private static void PrintUsage()
    {
        Console.WriteLine("Kitopia Diagnostics");
        Console.WriteLine("Usage: dotnet run --project tests/Kitopia.Diagnostics/Kitopia.Diagnostics.csproj -c Release -- <command> [args]");
        Console.WriteLine();
        Console.WriteLine("Commands:");
        foreach (var (name, summary, _) in Commands)
            Console.WriteLine($"  {name,-20} {summary}");
    }
}
