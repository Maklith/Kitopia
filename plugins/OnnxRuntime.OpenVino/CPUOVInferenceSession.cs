using Microsoft.ML.OnnxRuntime;
using PluginCore.Onnx;

namespace OnnxRuntime.OpenVino;

public class CPUOVInferenceSession : Shared.RuntimeSession, IInferenceSession
{
    private readonly OnnxRuntimeGpuWin _runtime;

    public CPUOVInferenceSession(OnnxRuntimeGpuWin runtime) => _runtime = runtime;

    public string Device => "CPU(OpenVino)";
    public bool? CheckAvailability()
    {
        using var options = new SessionOptions();
        _runtime.AppendExecutionProvider(options, OrtHardwareDeviceType.CPU);
        return Shared.RuntimeAvailabilityProbe.Check(options, requireExecutionProvider: true);
    }

    public override void InitSession(string modelPath, bool useCpuMemoryArena, int intraOpNumThreads)
    {
        using var sessionOptions = new SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_DISABLE_ALL };
        ConfigureSession(sessionOptions, useCpuMemoryArena, intraOpNumThreads);
        _runtime.AppendExecutionProvider(sessionOptions, OrtHardwareDeviceType.CPU, intraOpNumThreads);
        ReplaceSession(new InferenceSession(modelPath, sessionOptions));
    }

    public void InitSession(byte[] modelData)
    {
        using var sessionOptions = new SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_DISABLE_ALL };
        _runtime.AppendExecutionProvider(sessionOptions, OrtHardwareDeviceType.CPU);
        ReplaceSession(new InferenceSession(modelData, sessionOptions));
    }
}
