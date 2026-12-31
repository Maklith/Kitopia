using System.Buffers;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Services.Plugin;
using PluginCore.Onnx;
using Serilog;
using Tokenizers.HuggingFace.Tokenizer;

namespace Kitopia.Desktop.Features.Search.Semantic;

// Normalize directly into the float view of the byte[] that SQLite binds as a BLOB.
internal readonly struct EmbeddingVector(int dimensions)
{
    public byte[] Bytes { get; } = new byte[checked(dimensions * sizeof(float))];
    public Span<float> Values => MemoryMarshal.Cast<byte, float>(Bytes.AsSpan());
}

internal sealed class EmbeddingGemmaEmbeddingService : IDisposable
{
    public const int VectorDimensions = 768;
    public const int DocumentMaximumTokens = 8192;
    public const int IndexingMaximumTokens = 1024;
    public const int MetadataMaximumTokens = 1024;
    public const int QueryMaximumTokens = 512;
    public const string QueryInstruction = "task: search result | query: ";
    private const int BatchTokenBudget = 2048;
    private const long BatchAttentionBudget = 1024L * 1024;
    private const int MaximumBatchSize = 4;
    private const int MaximumImageTokens = EmbeddingGemmaImageProcessor.MaximumPatches / 9;
    private static readonly float[] EmptyNpuFeatures = new float[512];
    private static readonly float[] EmptyNpuImageFeatures = new float[MaximumImageTokens * 512];
    private readonly string _directoryPath;
    private readonly Tokenizer _tokenizer;
    private readonly bool _canSplitDocumentProbes;
    private readonly SemaphoreSlim _inferenceGate = new(1, 1);
    private IInferenceSession? _textSession;
    private IInferenceSession? _visionSession;
    private string? _textDevice;
    private string? _visionDevice;
    private (int BatchSize, int SequenceLength, int ImageTokens)? _textShape;

    internal EmbeddingGemmaEmbeddingService(string directoryPath)
    {
        _directoryPath = directoryPath;
        using var tokenizerFile = File.OpenRead(Path.Combine(directoryPath, "tokenizer.json"));
        var tokenizerHash = Convert.ToHexString(SHA256.HashData(tokenizerFile));
        ModelId = $"embeddinggemma-2-onnx-q4:{EmbeddingGemmaModelPackage.Revision}:768:ctx{DocumentMaximumTokens}:chunk{IndexingMaximumTokens}:metadata{MetadataMaximumTokens}:vision280:v2:{tokenizerHash}";
        _canSplitDocumentProbes = tokenizerHash == "4D777EF5BDC1AA36227ABDFB77C3E49E7B9C892D16E1B6BDA41C393504828BE4";
        _tokenizer = Tokenizer.FromFile(Path.Combine(directoryPath, "tokenizer.json"));
    }

    public string ModelId { get; }

    public static bool TryCreate(out EmbeddingGemmaEmbeddingService? service)
    {
        service = null;
        try
        {
            if (EmbeddingGemmaModelPackage.DirectoryPath is not { } directory || !EmbeddingGemmaModelPackage.IsComplete(directory)) return false;
            service = new EmbeddingGemmaEmbeddingService(directory);
            return true;
        }
        catch (Exception exception)
        {
            Log.Warning(exception, "Failed to load the EmbeddingGemma 2 Q4 processor.");
            return false;
        }
    }

    public static string FormatDocument(ReadOnlySpan<char> text, string? title = null) =>
        string.Concat("title: ", string.IsNullOrWhiteSpace(title) ? "none" : title, " | text: ", text);

    public (int Count, string Formatted) MeasureDocument(ReadOnlySpan<char> text, string? title)
    {
        var formatted = FormatDocument(text, title);
        return (_tokenizer.Encode(formatted, true).First().Ids.Count, formatted);
    }

    internal TokenCounter CreateDocumentCounter(string? title)
    {
        if (!_canSplitDocumentProbes) return text => MeasureDocument(text, title);

        // Only this tokenizer revision: no added token spans whitespace. LF only merges with LF;
        // the normalized space (▁) only occurs inside runs of ▁ or in the token >▁</.
        // No token joins a basic Han character with the CJK punctuation below. Split *before*
        // the separator so a leading space stays attached to the following word.
        const int minimumPart = 128;
        const int characterBudget = 64 * 1024;
        var cache = new Dictionary<(int Hash, int Length, bool First, bool Run), (int Count, string? Input)>();
        var retained = 0;
        return text =>
        {
            var count = 0;
            var first = true;
            do
            {
                var end = Math.Min(minimumPart, text.Length);
                while (end < text.Length)
                {
                    if (text[end] == '\n' && text[end - 1] != '\n' ||
                        text[end] == ' ' && text[end - 1] is not (' ' or '▁' or '>') ||
                        text[end - 1] is >= '\u4e00' and <= '\u9fff' && text[end] is '。' or '！' or '？' or '，' or '；' or '：' or '、') break;
                    end++;
                }
                var part = text[..end];
                // A run is identified exactly by character and length. Don't retain thousands
                // of repeated characters for each slightly different probe of an unbroken run.
                var run = end >= minimumPart && !part.ContainsAnyExcept(part[0]);
                var key = (run ? part[0] : string.GetHashCode(part), end, first, run);
                if (!cache.TryGetValue(key, out var probe) ||
                    !run && !probe.Input.AsSpan().EndsWith(part, StringComparison.Ordinal))
                {
                    var input = first ? FormatDocument(part, title) : part.ToString();
                    probe = (_tokenizer.Encode(input, first).First().Ids.Count, input);
                    if (cache.Count == 256 || !run && retained + input.Length > characterBudget)
                    {
                        cache.Clear();
                        retained = 0;
                    }
                    if (run) cache[key] = (probe.Count, null);
                    else if (input.Length <= characterBudget)
                    {
                        cache[key] = probe;
                        retained += input.Length;
                    }
                }
                count += probe.Count;
                if (end == text.Length) return (count, first ? probe.Input : null);
                first = false;
                text = text[end..];
            } while (true);
        };
    }

    internal long[] EncodeInput(string text, int maximumTokens)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumTokens, 2);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maximumTokens, DocumentMaximumTokens);
        var ids = _tokenizer.Encode(text, true).First().Ids;
        var tokens = new long[Math.Min(ids.Count, maximumTokens)];
        WriteTokenIds(ids, tokens);
        return tokens;
    }

    private static void WriteTokenIds(IReadOnlyList<uint> ids, Span<long> tokens)
    {
        for (var index = 0; index < tokens.Length; index++) tokens[index] = ids[index];
        // Right truncation reserves the tokenizer's EOS, as in Hugging Face post-processing.
        if (ids.Count > tokens.Length) tokens[^1] = 1;
    }

    public async Task<IReadOnlyList<EmbeddingVector>> EmbedAsync(
        IReadOnlyList<string> texts, int maximumTokens, CancellationToken cancellationToken)
    {
        if (texts.Count == 0) return [];
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumTokens, 2);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maximumTokens, DocumentMaximumTokens);
        var vectors = new List<EmbeddingVector>(texts.Count);
        var batch = new List<IReadOnlyList<uint>>(MaximumBatchSize);
        var sequenceLength = 0;
        var isNpu = ConfigManger.Config.OnnxTargetDevices.GetValueOrDefault(
            EmbeddingGemmaModelPackage.TextModelSignName, "CPU") == "NPU(OpenVino)";
        foreach (var text in texts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var tokens = _tokenizer.Encode(text, true).First().Ids;
            // Retain tokenizer-owned IDs until the final shape is known. Widen only into the ONNX input.
            var count = Math.Min(tokens.Count, maximumTokens);
            var tokenLength = count <= IndexingMaximumTokens
                ? (int)BitOperations.RoundUpToPowerOf2((uint)count)
                : count;
            var paddedLength = Math.Max(sequenceLength, tokenLength);
            // NPU requests retain batch=1; queue up to four independently bounded requests.
            if (batch.Count > 0 && (batch.Count == MaximumBatchSize
                                   || ((!isNpu || paddedLength > IndexingMaximumTokens)
                                       && (paddedLength * (batch.Count + 1) > BatchTokenBudget
                                           || (long)paddedLength * paddedLength * (batch.Count + 1) > BatchAttentionBudget))))
            {
                await InferTextBatchAsync(batch, maximumTokens, sequenceLength, Memory<float>.Empty, vectors, cancellationToken);
                batch.Clear();
                sequenceLength = 0;
            }
            batch.Add(tokens);
            sequenceLength = Math.Max(sequenceLength, tokenLength);
        }
        if (batch.Count > 0)
            await InferTextBatchAsync(batch, maximumTokens, sequenceLength, Memory<float>.Empty, vectors, cancellationToken);
        return vectors;
    }

    public async Task<IReadOnlyList<EmbeddingVector>> EmbedImagesAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? sharedImageHashes = null)
    {
        if (paths.Count == 0) return [];
        cancellationToken.ThrowIfCancellationRequested();
        var vectors = new List<EmbeddingVector>(paths.Count);
        using var pixelBuffer = MemoryPool<float>.Shared.Rent(EmbeddingGemmaImageProcessor.PixelCount);
        using var positionBuffer = MemoryPool<long>.Shared.Rent(EmbeddingGemmaImageProcessor.PositionCount);
        var pixels = pixelBuffer.Memory[..EmbeddingGemmaImageProcessor.PixelCount];
        var positions = positionBuffer.Memory[..EmbeddingGemmaImageProcessor.PositionCount];
        foreach (var path in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Memory<float> features;
            var softTokens = await Task.Run(
                () => EmbeddingGemmaImageProcessor.Process(path, pixels.Span, positions.Span, cancellationToken,
                    sharedImageHashes?.GetValueOrDefault(path)), cancellationToken);
            await _inferenceGate.WaitAsync(cancellationToken);
            try
            {
                features = await Task.Run(() =>
                {
                    var target = ConfigManger.Config.OnnxTargetDevices.GetValueOrDefault(EmbeddingGemmaModelPackage.VisionModelSignName, "CPU");
                    if (_visionDevice != target)
                    {
                        _visionSession?.Dispose();
                        _visionSession = null;
                    }
                    var isNpu = target == "NPU(OpenVino)";
                    if (_visionSession is null)
                    {
                        try
                        {
                            var visionDimensions = new Dictionary<string, long>
                            {
                                ["s11"] = 1,
                                ["s35"] = EmbeddingGemmaImageProcessor.MaximumPatches,
                                ["u0"] = MaximumImageTokens
                            };
                            _visionSession = CreateSession(target,
                                Path.Combine(_directoryPath, "onnx", "vision_encoder_q4.onnx"),
                                target == "NPU(OpenVino)" ? visionDimensions : null);
                        }
                        catch (Exception exception) when (isNpu && PluginOverall.GetOnnxRuntime("CPU") is not null)
                        {
                            // A failed NPU compile must not be retried for every image in the same batch.
                            Log.Warning(exception, "NPU vision session initialization failed; using one CPU fallback session for this service instance.");
                            _visionSession = CreateSession("CPU", Path.Combine(_directoryPath, "onnx", "vision_encoder_q4.onnx"));
                        }
                    }
                    _visionDevice = target;
                    var output = _visionSession.Infer(
                        [("pixel_position_ids", new Memory<int>([1, EmbeddingGemmaImageProcessor.MaximumPatches, 2]), positions)],
                        [("pixel_values", new Memory<int>([1, EmbeddingGemmaImageProcessor.MaximumPatches, 768]), pixels)],
                        "image_features", cancellationToken);
                    if (isNpu)
                    {
                        if (output.Length != softTokens * 512 && output.Length != MaximumImageTokens * 512)
                            throw new InvalidDataException($"Unexpected bounded vision embedding length {output.Length}.");
                        // CPU text sessions need only the valid prefix. NPU text pads a shorter
                        // result to the fixed 280-row input below.
                        if (ConfigManger.Config.OnnxTargetDevices.GetValueOrDefault(
                                EmbeddingGemmaModelPackage.TextModelSignName, "CPU") != "NPU(OpenVino)")
                            output = output[..(softTokens * 512)];
                    }
                    return output;
                }, cancellationToken);
            }
            finally
            {
                _inferenceGate.Release();
            }
            if (features.Length != softTokens * 512 && features.Length != MaximumImageTokens * 512)
                throw new InvalidDataException($"The vision encoder returned {features.Length} values for {softTokens} tokens.");
            await InferTextBatchAsync(null, softTokens + 4, softTokens + 4, features, vectors, cancellationToken);
        }
        return vectors;
    }

    private async Task InferTextBatchAsync(
        IReadOnlyList<IReadOnlyList<uint>>? batch, int maximumTokens, int sequenceLength,
        Memory<float> imageFeatures, List<EmbeddingVector> vectors, CancellationToken cancellationToken)
    {
        var target = ConfigManger.Config.OnnxTargetDevices.GetValueOrDefault(EmbeddingGemmaModelPackage.TextModelSignName, "CPU");
        var isNpu = target == "NPU(OpenVino)";
        if (isNpu)
        {
            // Fixed buckets avoid recompiling the same weights for each text or image length.
            sequenceLength = Math.Max(IndexingMaximumTokens,
                (int)BitOperations.RoundUpToPowerOf2((uint)sequenceLength));
            if (imageFeatures.IsEmpty)
                imageFeatures = EmptyNpuImageFeatures;
            else if (imageFeatures.Length < EmptyNpuImageFeatures.Length)
            {
                var paddedFeatures = new float[EmptyNpuImageFeatures.Length];
                imageFeatures.CopyTo(paddedFeatures);
                imageFeatures = paddedFeatures;
            }
        }
        var count = batch?.Count ?? 1;
        var ids = new long[count * sequenceLength];
        var mask = new long[ids.Length];
        if (batch is null)
        {
            ids[0] = 2;
            ids[1] = 255999;
            Array.Fill(ids, 258880L, 2, maximumTokens - 4);
            ids[maximumTokens - 2] = 258882;
            ids[maximumTokens - 1] = 1;
            Array.Fill(mask, 1L, 0, maximumTokens);
        }
        else
        {
            for (var index = 0; index < count; index++)
            {
                var length = Math.Min(batch[index].Count, maximumTokens);
                WriteTokenIds(batch[index], ids.AsSpan(index * sequenceLength, length));
                Array.Fill(mask, 1L, index * sequenceLength, length);
            }
        }
        Memory<float> output;
        Memory<float>[]? individualOutputs = null;
        await _inferenceGate.WaitAsync(cancellationToken);
        try
        {
            output = await Task.Run(() =>
            {
                // Gemma's NPU batch>1 results are incorrect; concurrent runs each keep batch=1.
                var runtimeBatchSize = isNpu ? 1 : count;
                var features = imageFeatures;
                var unusedFeatures = isNpu ? EmptyNpuFeatures.AsMemory() : Memory<float>.Empty;
                (int, int, int)? shape = isNpu ? (runtimeBatchSize, sequenceLength, features.Length / 512) : null;
                if (_textDevice != target)
                {
                    _textSession?.Dispose();
                    _textSession = null;
                    _textShape = null;
                }
                else if (_textShape != shape)
                {
                    // One resident NPU graph prevents shape changes from doubling accelerator memory.
                    _textSession?.Dispose();
                    _textSession = null;
                }
                // Track the requested device so CPU recovery lasts until pause/reload or a device change.
                _textDevice = target;
                _textShape = shape;
                var runtimeTarget = target;
                for (var attempt = 0; ; attempt++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        var session = _textSession;
                        if (session is null)
                        {
                            try
                            {
                                session = CreateSession(runtimeTarget, Path.Combine(_directoryPath, "onnx", "model_q4.onnx"),
                                    isNpu ? new Dictionary<string, long>
                                    {
                                        ["batch_size"] = runtimeBatchSize,
                                        ["sequence_length"] = sequenceLength,
                                        ["num_image_tokens"] = features.Length / 512,
                                        ["num_video_tokens"] = 1,
                                        ["num_audio_tokens"] = 1
                                    } : null);
                                _textSession = session;
                            }
                            catch (Exception exception) when (runtimeTarget == "NPU(OpenVino)"
                                                               && PluginOverall.GetOnnxRuntime("CPU") is not null)
                            {
                                // Keep a compiler failure from causing one retry per pending item.
                                Log.Warning(exception, "NPU text session initialization failed; using one CPU fallback session for this service instance.");
                                runtimeTarget = "CPU";
                                session = CreateSession(runtimeTarget, Path.Combine(_directoryPath, "onnx", "model_q4.onnx"));
                                _textSession = session;
                            }
                        }
                        Memory<float> InferItem(int index) => session.Infer(
                            [
                                ("input_ids", new Memory<int>([runtimeBatchSize, sequenceLength]),
                                    ids.AsMemory(index * sequenceLength, runtimeBatchSize * sequenceLength)),
                                ("attention_mask", new Memory<int>([runtimeBatchSize, sequenceLength]),
                                    mask.AsMemory(index * sequenceLength, runtimeBatchSize * sequenceLength))
                            ],
                            [
                                // No placeholder token selects these zero rows; NPU rejects empty tensors.
                                ("image_features", new Memory<int>([features.Length / 512, 512]), features),
                                ("video_features", new Memory<int>([unusedFeatures.Length / 512, 512]), unusedFeatures),
                                ("audio_features", new Memory<int>([unusedFeatures.Length / 512, 512]), unusedFeatures)
                            ], "sentence_embedding", cancellationToken);
                        if (!isNpu || count == 1) return InferItem(0);
                        var batchOutputs = new Memory<float>[count];
                        Parallel.For(0, count, new ParallelOptions
                        {
                            MaxDegreeOfParallelism = MaximumBatchSize,
                            CancellationToken = cancellationToken
                        }, index => batchOutputs[index] = InferItem(index));
                        individualOutputs = batchOutputs;
                        return Memory<float>.Empty;
                    }
                    catch (OutOfMemoryException exception) when (runtimeTarget == "GPU(CUDA)"
                                                               && (_textSession is null || _textSession.Device == "GPU(CUDA)"))
                    {
                        _textSession?.Dispose();
                        _textSession = null;
                        if (_visionSession?.Device == "GPU(CUDA)")
                        {
                            _visionSession.Dispose();
                            _visionSession = null;
                        }
                        cancellationToken.ThrowIfCancellationRequested();
                        if (attempt == 0)
                        {
                            Log.Warning(exception, "CUDA allocation failed for embedding batch {Count} x {Length}; retrying with a fresh session.",
                                count, sequenceLength);
                        }
                        else if (attempt == 1 && PluginOverall.GetOnnxRuntime("CPU") is not null)
                        {
                            Log.Warning(exception, "CUDA allocation failed after reload for embedding batch {Count} x {Length}; using CPU until sessions are released.",
                                count, sequenceLength);
                            runtimeTarget = "CPU";
                        }
                        else
                        {
                            throw;
                        }
                    }
                }
            }, cancellationToken);
        }
        finally
        {
            _inferenceGate.Release();
        }
        if (individualOutputs is null && output.Length != count * VectorDimensions)
            throw new InvalidDataException($"Unexpected sentence embedding length {output.Length}.");
        for (var index = 0; index < count; index++)
        {
            var row = individualOutputs is null
                ? output.Slice(index * VectorDimensions, VectorDimensions)
                : individualOutputs[index];
            if (row.Length != VectorDimensions)
                throw new InvalidDataException($"Unexpected sentence embedding length {row.Length}.");
            var values = row.Span;
            var squaredLength = 0d;
            foreach (var value in values)
            {
                if (!float.IsFinite(value)) throw new InvalidDataException("The embedding contains a non-finite value.");
                squaredLength += (double)value * value;
            }
            if (squaredLength < 1e-16) throw new InvalidDataException("The model returned a zero embedding.");
            var length = Math.Sqrt(squaredLength);
            var vector = new EmbeddingVector(VectorDimensions);
            var destination = vector.Values;
            for (var component = 0; component < destination.Length; component++) destination[component] = (float)(values[component] / length);
            vectors.Add(vector);
        }
    }

    private IInferenceSession CreateSession(string target, string fileName,
        IReadOnlyDictionary<string, long>? freeDimensionOverrides = null)
    {
        var runtime = PluginOverall.GetOnnxRuntime(target)
                      ?? throw new InvalidOperationException($"The {target} ONNX Runtime plugin is not available.");
        var session = runtime();
        try
        {
            var threads = Math.Max(1, Environment.ProcessorCount *
                Math.Clamp(ConfigManger.Config.indexingMaximumCpuUsagePercent, 1, 100) / 100);
            var gpuMemoryLimit = (long)Math.Clamp(ConfigManger.Config.inferenceMaximumGpuMemoryMiB, 128, 32768) * 1024 * 1024;
            var started = Stopwatch.GetTimestamp();
            if (target == "NPU(OpenVino)")
                Log.Information("Initializing {Model} for NPU with dimensions {@Dimensions}; compiled graphs are cached on disk.",
                    fileName, freeDimensionOverrides);
            session.InitSession(fileName, useCpuMemoryArena: true, threads,
                gpuMemoryLimit, freeDimensionOverrides);
            if (target == "NPU(OpenVino)")
                Log.Information("NPU session initialization for {Model} completed in {ElapsedSeconds:F1} seconds.",
                    fileName, Stopwatch.GetElapsedTime(started).TotalSeconds);
            return session;
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    public async Task ReleaseSessionsAsync()
    {
        await _inferenceGate.WaitAsync();
        try
        {
            _visionSession?.Dispose();
            _textSession?.Dispose();
            _visionSession = null;
            _textSession = null;
            _visionDevice = null;
            _textDevice = null;
            _textShape = null;
        }
        finally
        {
            _inferenceGate.Release();
        }
    }

    public void Dispose()
    {
        _visionSession?.Dispose();
        _textSession?.Dispose();
        _tokenizer.Dispose();
        _inferenceGate.Dispose();
    }
}
