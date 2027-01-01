using System.Runtime.InteropServices;
using Microsoft.ML.OnnxRuntime;
using PluginCore.Onnx;

namespace OnnxRuntime.Gpu.Win;

public class MInferenceSession : Shared.RuntimeSession, IInferenceSession
{
    static MInferenceSession() => Shared.RuntimeAvailabilityProbe.ConfigureNativeLibraryResolution();

    // Preload once before ORT initializes CUDA. Keep handles alive for its native providers.
    private static readonly Lazy<nint[]> _cudnnLibraries = new(() => LoadCudnnLibraries(GetCudnnDirectories()));

    public string Device => "GPU(CUDA)";
    public bool? CheckAvailability()
    {
        _ = _cudnnLibraries.Value;
        using var options = new SessionOptions();
        options.AppendExecutionProvider_CUDA();
        return Shared.RuntimeAvailabilityProbe.Check(options, requireExecutionProvider: true, requireCudnn: true);
    }

    public override void InitSession(string modelPath, bool useCpuMemoryArena, int intraOpNumThreads) =>
        InitSession(modelPath, useCpuMemoryArena, intraOpNumThreads, gpuMemoryLimitBytes: 0);

    public void InitSession(string modelPath, bool useCpuMemoryArena, int intraOpNumThreads, long gpuMemoryLimitBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(gpuMemoryLimitBytes);
        _ = _cudnnLibraries.Value;
        using var sessionOptions = new SessionOptions();
        ConfigureSession(sessionOptions, useCpuMemoryArena, intraOpNumThreads);
        using var cudaOptions = new OrtCUDAProviderOptions();
        var providerOptions = new Dictionary<string, string> { ["arena_extend_strategy"] = "kSameAsRequested" };
        if (gpuMemoryLimitBytes > 0)
            providerOptions["gpu_mem_limit"] = gpuMemoryLimitBytes.ToString(System.Globalization.CultureInfo.InvariantCulture);
        cudaOptions.UpdateOptions(providerOptions);
        sessionOptions.AppendExecutionProvider_CUDA(cudaOptions);
        InferenceSession session;
        try
        {
            session = new InferenceSession(modelPath, sessionOptions);
        }
        catch (OnnxRuntimeException exception) when (IsAllocationFailure(exception))
        {
            throw new OutOfMemoryException("CUDA could not load the model within the available GPU memory or arena limit.", exception);
        }
        ReplaceSession(session);
    }

    public void InitSession(byte[] modelData)
    {
        _ = _cudnnLibraries.Value;
        using var sessionOptions = new SessionOptions();
        sessionOptions.AppendExecutionProvider_CUDA();
        ReplaceSession(new InferenceSession(modelData, sessionOptions));
    }

    public override Memory<float> Infer(
        List<(string, Memory<int>, Memory<long>)> int64Inputs,
        List<(string, Memory<int>, Memory<float>)> floatInputs,
        string outputName,
        CancellationToken cancellationToken)
    {
        try
        {
            return base.Infer(int64Inputs, floatInputs, outputName, cancellationToken);
        }
        catch (OnnxRuntimeException exception) when (IsAllocationFailure(exception))
        {
            throw new OutOfMemoryException("CUDA could not allocate inference memory within the available GPU memory or arena limit.", exception);
        }
    }

    // ORT reports allocator failures as FAIL, the same code used by unrelated execution errors.
    private static bool IsAllocationFailure(OnnxRuntimeException exception) =>
        (exception.Message.Contains("BFCArena::AllocateRawInternal", StringComparison.Ordinal)
         && (exception.Message.Contains("Available memory of", StringComparison.Ordinal)
             || exception.Message.Contains("Failed to allocate memory for requested buffer of size", StringComparison.Ordinal)))
        || exception.Message.Contains("CUDA failure 2: out of memory", StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string> GetCudnnDirectories()
    {
        var pluginDirectory = Path.GetDirectoryName(typeof(MInferenceSession).Assembly.Location)!;
        yield return pluginDirectory;
        yield return Path.Combine(pluginDirectory, "runtimes", "win-x64", "native");
        yield return AppContext.BaseDirectory;
        if (Environment.GetEnvironmentVariable("CUDNN_PATH") is { Length: > 0 } configured)
        {
            yield return configured;
            var bin = Path.Combine(configured, "bin");
            yield return bin;
            if (Directory.Exists(bin))
                foreach (var directory in Directory.EnumerateDirectories(bin, "13.*"))
                    yield return directory;
        }
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NVIDIA", "CUDNN");
        if (Directory.Exists(root))
        {
            foreach (var version in Directory.EnumerateDirectories(root, "v9.*")
                         .OrderByDescending(path => Version.TryParse(Path.GetFileName(path).AsSpan(1), out var parsed) ? parsed : new Version()))
            {
                var bin = Path.Combine(version, "bin");
                if (!Directory.Exists(bin)) continue;
                foreach (var directory in Directory.EnumerateDirectories(bin, "13.*")
                             .OrderByDescending(path => Version.TryParse(Path.GetFileName(path), out var parsed) ? parsed : new Version()))
                    yield return directory;
            }
        }
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator,
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            yield return directory.Trim('"');
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nuint GetCudnnCudaVersion();

    private static nint[] LoadCudnnLibraries(IEnumerable<string> directories)
    {
        foreach (var directory in directories.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var path = Path.Combine(directory, "cudnn64_9.dll");
            if (!File.Exists(path)) continue;
            var handles = new List<nint>();
            try
            {
                // cuDNN 9 loads components lazily; preload them by absolute path as ORT recommends.
                foreach (var name in new[]
                         {
                             "cudnn_engines_runtime_compiled64_9.dll", "cudnn_engines_precompiled64_9.dll",
                             "cudnn_heuristic64_9.dll", "cudnn_ops64_9.dll", "cudnn_adv64_9.dll",
                             "cudnn_graph64_9.dll", "cudnn_cnn64_9.dll", "cudnn_engines_tensor_ir64_9.dll"
                         })
                {
                    var component = Path.Combine(directory, name);
                    if (name == "cudnn_engines_tensor_ir64_9.dll" && !File.Exists(component)) continue;
                    handles.Add(NativeLibrary.Load(component));
                }
                var handle = NativeLibrary.Load(path);
                handles.Add(handle);
                var cudaVersion = Marshal.GetDelegateForFunctionPointer<GetCudnnCudaVersion>(
                    NativeLibrary.GetExport(handle, "cudnnGetCudartVersion"))();
                if (cudaVersion < 13000 || cudaVersion >= 14000)
                    throw new NotSupportedException(
                        $"'{path}' was built for CUDA {cudaVersion / 1000}, but this plugin requires cuDNN 9 for CUDA 13. " +
                        "Correct CUDNN_PATH or PATH, then restart Kitopia.");
                return handles.ToArray();
            }
            catch (Exception exception)
            {
                for (var index = handles.Count - 1; index >= 0; index--) NativeLibrary.Free(handles[index]);
                throw new DllNotFoundException($"Failed to preload cuDNN 9 for CUDA 13 from '{directory}': {exception.Message}", exception);
            }
        }
        throw new DllNotFoundException(
            "cuDNN 9 for CUDA 13 was not found (cudnn64_9.dll). Install the CUDA 13 build of cuDNN 9, " +
            "or add its DLL directory to CUDNN_PATH or PATH, then restart Kitopia.");
    }
}
