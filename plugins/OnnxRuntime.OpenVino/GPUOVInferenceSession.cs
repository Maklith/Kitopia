using Microsoft.ML.OnnxRuntime;
using PluginCore.Onnx;

namespace OnnxRuntime.OpenVino;

public class GPUOVInferenceSession : Shared.RuntimeSession, IInferenceSession
{
    private readonly OnnxRuntimeGpuWin _runtime;

    public GPUOVInferenceSession(OnnxRuntimeGpuWin runtime) => _runtime = runtime;

    public string Device => "GPU(OpenVino)";
    public bool? CheckAvailability()
    {
        using var options = new SessionOptions();
        _runtime.AppendExecutionProvider(options, OrtHardwareDeviceType.GPU);
        return Shared.RuntimeAvailabilityProbe.Check(options, requireExecutionProvider: true);
    }

    public override void InitSession(string modelPath, bool useCpuMemoryArena, int intraOpNumThreads)
    {
        using var sessionOptions = new SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_DISABLE_ALL };
        ConfigureSession(sessionOptions, useCpuMemoryArena, intraOpNumThreads);
        _runtime.AppendExecutionProvider(sessionOptions, OrtHardwareDeviceType.GPU);
        ReplaceSession(new InferenceSession(modelPath, sessionOptions));
    }

    public void InitSession(byte[] modelData)
    {
        using var sessionOptions = new SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_DISABLE_ALL };
        _runtime.AppendExecutionProvider(sessionOptions, OrtHardwareDeviceType.GPU);
        ReplaceSession(new InferenceSession(modelData, sessionOptions));
    }
}
