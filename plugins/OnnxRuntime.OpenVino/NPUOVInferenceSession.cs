using Microsoft.ML.OnnxRuntime;
using PluginCore.Onnx;

namespace OnnxRuntime.OpenVino;

public class NPUOVInferenceSession : Shared.RuntimeSession, IInferenceSession
{
    private readonly OnnxRuntimeGpuWin _runtime;

    public NPUOVInferenceSession(OnnxRuntimeGpuWin runtime) => _runtime = runtime;

    public string Device => "NPU(OpenVino)";
    public bool? CheckAvailability()
    {
        using var options = new SessionOptions();
        _runtime.AppendExecutionProvider(options, OrtHardwareDeviceType.NPU);
        return Shared.RuntimeAvailabilityProbe.Check(options, requireExecutionProvider: true);
    }

    public override void InitSession(string modelPath, bool useCpuMemoryArena, int intraOpNumThreads)
        => InitSession(modelPath, useCpuMemoryArena, intraOpNumThreads, 0, null);

    public void InitSession(string modelPath, bool useCpuMemoryArena, int intraOpNumThreads,
        long gpuMemoryLimitBytes, IReadOnlyDictionary<string, long>? freeDimensionOverrides)
    {
        var hasStaticDimensions = freeDimensionOverrides is { Count: > 0 };
        using var sessionOptions = new SessionOptions
        {
            // Basic optimization propagates overrides through Shape/Range/Reshape before NPU compilation.
            GraphOptimizationLevel = hasStaticDimensions ? GraphOptimizationLevel.ORT_ENABLE_BASIC : GraphOptimizationLevel.ORT_DISABLE_ALL
        };
        ConfigureSession(sessionOptions, useCpuMemoryArena, intraOpNumThreads);
        if (hasStaticDimensions)
            foreach (var (name, value) in freeDimensionOverrides!)
                sessionOptions.AddFreeDimensionOverrideByName(name, value);
        // ORT retains unsupported auxiliary operations, such as RotaryEmbedding, on CPU.
        _runtime.AppendExecutionProvider(sessionOptions, OrtHardwareDeviceType.NPU, allowCpuFallback: hasStaticDimensions);
        ReplaceSession(new InferenceSession(modelPath, sessionOptions));
    }

    public void InitSession(byte[] modelData)
    {
        using var sessionOptions = new SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_DISABLE_ALL };
        _runtime.AppendExecutionProvider(sessionOptions, OrtHardwareDeviceType.NPU);
        ReplaceSession(new InferenceSession(modelData, sessionOptions));
    }
}
