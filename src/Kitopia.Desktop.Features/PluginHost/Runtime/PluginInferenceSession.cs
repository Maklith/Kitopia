using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using PluginCore.Onnx;

namespace Kitopia.Desktop.Features.Services.Plugin;

// Forward every overload, including SDK default methods: dropping an overload loses backend-specific options.
internal sealed class PluginInferenceSession(IInferenceSession backend, PluginCalls calls,
    ConcurrentDictionary<PluginInferenceSession, IServiceScope>? scopes = null) : IInferenceSession
{
    private IInferenceSession? _backend = backend;
    private IInferenceSession Session => _backend ?? throw new ObjectDisposedException(nameof(PluginInferenceSession));

    public string Device { get { using var call = calls.Enter(); return Session.Device; } }
    public IReadOnlyList<string> InputNames { get { using var call = calls.Enter(); return Session.InputNames; } }
    public IReadOnlyList<int[]> OutputShape { get { using var call = calls.Enter(); return Session.OutputShape; } }

    public bool? CheckAvailability()
    {
        using var call = calls.Enter();
        return Session.CheckAvailability();
    }

    public void InitSession(string modelPath)
    {
        using var call = calls.Enter();
        Session.InitSession(modelPath);
    }

    public void InitSession(string modelPath, bool useCpuMemoryArena)
    {
        using var call = calls.Enter();
        Session.InitSession(modelPath, useCpuMemoryArena);
    }

    public void InitSession(string modelPath, bool useCpuMemoryArena, int intraOpNumThreads)
    {
        using var call = calls.Enter();
        Session.InitSession(modelPath, useCpuMemoryArena, intraOpNumThreads);
    }

    public void InitSession(string modelPath, bool useCpuMemoryArena, int intraOpNumThreads, long gpuMemoryLimitBytes)
    {
        using var call = calls.Enter();
        Session.InitSession(modelPath, useCpuMemoryArena, intraOpNumThreads, gpuMemoryLimitBytes);
    }

    public void InitSession(string modelPath, bool useCpuMemoryArena, int intraOpNumThreads, long gpuMemoryLimitBytes,
        IReadOnlyDictionary<string, long>? freeDimensionOverrides)
    {
        using var call = calls.Enter();
        Session.InitSession(modelPath, useCpuMemoryArena, intraOpNumThreads, gpuMemoryLimitBytes, freeDimensionOverrides);
    }

    public void InitSession(byte[] modelData)
    {
        using var call = calls.Enter();
        Session.InitSession(modelData);
    }

    public Memory<float> Infer(List<(string, Memory<int>, Memory<float>)> inputs)
    {
        using var call = calls.Enter();
        return Session.Infer(inputs);
    }

    public Memory<float> Infer(List<(string, Memory<int>, Memory<float>)> inputs, CancellationToken cancellationToken)
    {
        using var call = calls.Enter();
        return Session.Infer(inputs, cancellationToken);
    }

    public Memory<float> InferInt64(List<(string, Memory<int>, Memory<long>)> inputs)
    {
        using var call = calls.Enter();
        return Session.InferInt64(inputs);
    }

    public Memory<float> InferInt64(List<(string, Memory<int>, Memory<long>)> inputs, string outputName)
    {
        using var call = calls.Enter();
        return Session.InferInt64(inputs, outputName);
    }

    public Memory<float> InferInt64(List<(string, Memory<int>, Memory<long>)> inputs, string outputName,
        CancellationToken cancellationToken)
    {
        using var call = calls.Enter();
        return Session.InferInt64(inputs, outputName, cancellationToken);
    }

    public Memory<float> Infer(List<(string, Memory<int>, Memory<long>)> int64Inputs,
        List<(string, Memory<int>, Memory<float>)> floatInputs, string outputName, CancellationToken cancellationToken)
    {
        using var call = calls.Enter();
        return Session.Infer(int64Inputs, floatInputs, outputName, cancellationToken);
    }

    public void Dispose()
    {
        using var call = calls.TryEnter();
        if (call is not null) Release();
    }

    internal void Release()
    {
        var session = Interlocked.Exchange(ref _backend, null);
        if (session is null) return;
        if (scopes is null) session.Dispose();
        else if (scopes.TryRemove(this, out var scope)) scope.Dispose();
    }
}
