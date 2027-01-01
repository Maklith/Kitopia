using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace OnnxRuntime.Shared;

// Concrete devices implement IInferenceSession so their optional initialization overloads bind through the SDK.
public abstract class RuntimeSession : IDisposable
{
    private InferenceSession? _session;
    private string[] _firstOutput = [];

    public IReadOnlyList<string> InputNames => _session?.InputNames ?? [];
    public IReadOnlyList<int[]> OutputShape { get; private set; } = [];

    public void InitSession(string modelPath) => InitSession(modelPath, useCpuMemoryArena: true);

    public void InitSession(string modelPath, bool useCpuMemoryArena) => InitSession(modelPath, useCpuMemoryArena, 0);

    public abstract void InitSession(string modelPath, bool useCpuMemoryArena, int intraOpNumThreads);

    private protected static void ConfigureSession(SessionOptions options, bool useCpuMemoryArena, int intraOpNumThreads)
    {
        options.EnableCpuMemArena = useCpuMemoryArena;
        options.EnableMemoryPattern = false;
        options.IntraOpNumThreads = intraOpNumThreads;
        options.InterOpNumThreads = 1;
        options.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
        options.AddSessionConfigEntry("session.inter_op.allow_spinning", "0");
    }

    private protected void ReplaceSession(InferenceSession session)
    {
        try
        {
            var shapes = session.OutputNames.Select(name => session.OutputMetadata[name].Dimensions).ToArray();
            _firstOutput = session.OutputNames.Take(1).ToArray();
            OutputShape = shapes;
        }
        catch
        {
            session.Dispose();
            throw;
        }
        var previous = _session;
        _session = session;
        previous?.Dispose();
    }

    public Memory<float> Infer(List<(string, Memory<int>, Memory<float>)> inputs) =>
        Run(null, inputs, _firstOutput);

    public Memory<float> Infer(List<(string, Memory<int>, Memory<float>)> inputs, CancellationToken cancellationToken) =>
        Run(null, inputs, _firstOutput, cancellationToken);

    public Memory<float> InferInt64(List<(string, Memory<int>, Memory<long>)> inputs) =>
        Run(inputs, null, _firstOutput);

    public Memory<float> InferInt64(List<(string, Memory<int>, Memory<long>)> inputs, string outputName) =>
        Run(inputs, null, [outputName]);

    public Memory<float> InferInt64(List<(string, Memory<int>, Memory<long>)> inputs, string outputName,
        CancellationToken cancellationToken) => Run(inputs, null, [outputName], cancellationToken);

    public virtual Memory<float> Infer(List<(string, Memory<int>, Memory<long>)> int64Inputs,
        List<(string, Memory<int>, Memory<float>)> floatInputs, string outputName, CancellationToken cancellationToken) =>
        Run(int64Inputs, floatInputs, [outputName], cancellationToken);

    private Memory<float> Run(List<(string, Memory<int>, Memory<long>)>? int64Inputs,
        List<(string, Memory<int>, Memory<float>)>? floatInputs, string[] outputNames,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var session = _session ?? throw new InvalidOperationException("The inference session has not been initialized.");
        var inputs = new List<NamedOnnxValue>((int64Inputs?.Count ?? 0) + (floatInputs?.Count ?? 0));
        if (int64Inputs is not null)
            foreach (var (name, shape, data) in int64Inputs)
                inputs.Add(NamedOnnxValue.CreateFromTensor(name, new DenseTensor<long>(data, shape.Span)));
        if (floatInputs is not null)
            foreach (var (name, shape, data) in floatInputs)
                inputs.Add(NamedOnnxValue.CreateFromTensor(name, new DenseTensor<float>(data, shape.Span)));

        using var options = cancellationToken.CanBeCanceled ? new RunOptions() : null;
        using var registration = cancellationToken.Register(static state => ((RunOptions)state!).Terminate = true, options);
        try
        {
            using var outputs = options is null
                ? session.Run(inputs, outputNames)
                : session.Run(inputs, outputNames, options);
            cancellationToken.ThrowIfCancellationRequested();
            // The returned memory must outlive the native outputs.
            return outputs[0].AsTensor<float>().ToArray();
        }
        catch (OnnxRuntimeException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
    }

    public void Dispose()
    {
        _session?.Dispose();
        _session = null;
        _firstOutput = [];
        OutputShape = [];
    }
}
