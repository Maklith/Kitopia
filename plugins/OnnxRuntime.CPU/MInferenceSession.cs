using Microsoft.ML.OnnxRuntime;
using PluginCore.Onnx;

namespace OnnxRuntime.CPU;

public class MInferenceSession : Shared.RuntimeSession, IInferenceSession
{
    static MInferenceSession() => Shared.RuntimeAvailabilityProbe.ConfigureNativeLibraryResolution();

    public string Device => "CPU";
    public bool? CheckAvailability()
    {
        using var options = new SessionOptions();
        return Shared.RuntimeAvailabilityProbe.Check(options, requireExecutionProvider: false);
    }

    public override void InitSession(string modelPath, bool useCpuMemoryArena, int intraOpNumThreads)
    {
        using var sessionOptions = new SessionOptions();
        ConfigureSession(sessionOptions, useCpuMemoryArena, intraOpNumThreads);
        ReplaceSession(new InferenceSession(modelPath, sessionOptions));
    }

    public void InitSession(byte[] modelData)
    {
        using var sessionOptions = new SessionOptions();
        ReplaceSession(new InferenceSession(modelData, sessionOptions));
    }
}
