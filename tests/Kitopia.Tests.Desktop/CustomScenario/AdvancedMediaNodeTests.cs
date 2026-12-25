using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using KitopiaEx.CustomScenarioMethods;
using KitopiaTest.Services;
using PluginCore.CustomScenario.Attribute.Scenario;
using PluginCore.Media;
using ExtensionPlugin = KitopiaEx.KitopiaEx;

namespace KitopiaTest.CustomScenario;

[TestClass]
[DoNotParallelize]
public sealed class AdvancedMediaNodeTests
{
    private readonly AdvancedMediaNodes _nodes = new();
    private readonly FfmpegNodes _basic = new();
    private readonly Ffmpeg? _previous = ExtensionPlugin.Ffmpeg;
    private readonly PropertyInfo _tools = typeof(ExtensionPlugin).GetProperty(nameof(ExtensionPlugin.Ffmpeg))!;
    private string _directory = null!;
    public TestContext TestContext { get; set; } = null!;

    [TestInitialize]
    public void Initialize()
    {
        _directory = Path.Combine(TestContext.TestRunDirectory!, $"Advanced media {Guid.NewGuid():N}");
        Directory.CreateDirectory(_directory);
    }

    [TestCleanup]
    public void Cleanup()
    {
        _tools.SetValue(null, _previous);
        Directory.Delete(_directory, true);
    }

    [TestMethod]
    public void Nodes_DeclareUniqueIdsEditablePortsAndBilingualLabels()
    {
        var type = typeof(AdvancedMediaNodes);
        var ids = typeof(FfmpegNodes).GetMethods().Select(m => m.GetCustomAttribute<ScenarioMethodAttribute>()?.Id).ToHashSet();
        var labels = new HashSet<string> { type.GetCustomAttribute<ScenarioMethodCategoryAttribute>()!.Name };
        foreach (var method in type.GetMethods(BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public))
        {
            var node = method.GetCustomAttribute<ScenarioMethodAttribute>();
            Assert.IsNotNull(node);
            Assert.IsTrue(ids.Add(node.Id), node.Id);
            Assert.AreEqual("lang.kitopiaex." + node.Id, node.Name);
            labels.Add(node.Name);
            labels.Add(node.Name + ".description");
            labels.Add(node.GetParameterName("return"));
            var parameters = method.GetParameters();
            Assert.AreEqual(typeof(CancellationToken), parameters[^1].ParameterType);
            foreach (var parameter in parameters[..^1])
            {
                Assert.IsTrue(parameter.IsDefined(typeof(SelfInput)) && parameter.HasDefaultValue, parameter.Name);
                labels.Add(node.GetParameterName(parameter.Name));
            }
        }
        foreach (var culture in new[] { "zh-CN", "en-US" })
        {
            using var stream = type.Assembly.GetManifestResourceStream($"KitopiaEx.lang.{culture}.json");
            Assert.IsNotNull(stream);
            using var json = JsonDocument.Parse(stream);
            foreach (var label in labels)
                Assert.IsTrue(json.RootElement.TryGetProperty(label, out var value) &&
                    !string.IsNullOrWhiteSpace(value.GetString()), $"{culture}: {label}");
        }
    }

    [TestMethod]
    public async Task Nodes_RejectUnlistedFiltersAndOutOfRangeValuesBeforeProcessing()
    {
        var path = Path.Combine(_directory, "missing.mp4");
        foreach (var filter in new[] { "movie=clip.mp4", "gray;[0:v]hflip", "blur:3[out]", "gray,,mirror",
                     "rotate:45", "crop:0:0:41:30", "volume:100", "-i file", string.Join(",", Enumerable.Repeat("flip", 17)) })
            await Assert.ThrowsAsync<ArgumentException>(() => _nodes.EncodeVideo(path, filters: filter));
        foreach (var filter in new[] { "amovie=clip.wav", "volume:50;anull", "volume:401", "tempo:25,tempo:25", "gray" })
            await Assert.ThrowsAsync<ArgumentException>(() => _nodes.EncodeAudio(path, filters: filter));
        foreach (var filter in new[] { "movie:clip.mp4", "gray,drawtext=textfile=foo", "metadata=mode=print:file=out",
                     "color:-101:100:100", "color:0:301:100", "color:0:100:301", "color:0:100:100;hflip", "blur:2\0" })
            await Assert.ThrowsAsync<ArgumentException>(() => _nodes.ApplyFilters(path, filter, "volume:50"));
        foreach (var filter in new[] { "tempo:125", "bass:-21", "treble:21", "bass:--3", "volume:1.5",
                     "volume:50,amovie:other.wav", "ametadata=mode=print:file=out", "-filter_complex", "normalize".PadRight(513) })
            await Assert.ThrowsAsync<ArgumentException>(() => _nodes.ApplyFilters(path, "flip", filter));
        await Assert.ThrowsAsync<ArgumentException>(() => _nodes.ApplyFilters(path));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _nodes.AdjustVolume(path, -1));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _nodes.AdjustVolume(path, 401));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _nodes.FlipVideo(path, bitrateKbps: 63));
        await Assert.ThrowsAsync<OperationCanceledException>(() => _nodes.ApplyFilters(path, "gray", ct: new CancellationToken(true)));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _nodes.CropVideo(path, x: -1));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _nodes.RotateVideo(path, 360));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _nodes.ChangeVideoSpeed(path, 0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _nodes.ChangeAudioSpeed(path, 401));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _nodes.EncodeVideo(path, keyInterval: 0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _nodes.EncodeVideo(path, (VideoEncoder)99));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _nodes.EncodeAudio(path, channels: 3));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _nodes.FadeAudio(path, double.NaN));
        await Assert.ThrowsAsync<ArgumentException>(() => _nodes.FadeVideo(path, 0, 0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _nodes.ExtractFrames(path, maxFrames: 1001));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _nodes.ExtractFrames(path, durationSeconds: 0));
        await Assert.ThrowsAsync<ArgumentException>(() => _nodes.ExtractFrames(path, outputDirectory: "relative"));
        await Assert.ThrowsAsync<OperationCanceledException>(() => _nodes.ExtractFrames(path, ct: new CancellationToken(true)));
        Assert.AreEqual(0, Directory.GetFileSystemEntries(_directory).Length);
    }

    [TestMethod]
    [TestCategory("Ffmpeg")]
    public async Task VideoNodes_ChainGeometrySpeedAndWatermark_KeepExpectedStreams()
    {
        var source = await CreateClip();
        var original = await File.ReadAllBytesAsync(source);
        var cropped = await _nodes.CropVideo(source, 8, 4, 96, 64);
        var rotated = await _nodes.RotateVideo(cropped, 270);
        var stamp = await _basic.ExtractFrame(rotated);
        var marked = await _nodes.WatermarkVideo(source, stamp, 12, 0);
        var metadata = await _nodes.ReadMediaInfo(rotated);
        Assert.AreEqual("64x96", (string?)metadata["resolution"]);
        Assert.AreEqual("h264", (string?)metadata["videoCodec"]);
        Assert.AreEqual("aac", (string?)metadata["audioCodec"]);
        Assert.AreEqual(20d, (double)metadata["fps"]!, 0.01);
        Assert.AreEqual(1d, await _basic.ReadDuration(marked), 0.12);
        var fast = await _nodes.ChangeVideoSpeed(marked, 200);
        Assert.AreEqual(0.5, await _basic.ReadDuration(fast), 0.15);
        var silent = await _basic.RemoveAudio(source);
        var slow = await _nodes.ChangeVideoSpeed(silent, 50);
        Assert.AreEqual(2d, await _basic.ReadDuration(slow), 0.15);
        Assert.IsNull((await _nodes.ReadMediaInfo(slow))["audioCodec"]);
        CollectionAssert.AreEqual(original, await File.ReadAllBytesAsync(source));
    }

    [TestMethod]
    [TestCategory("Ffmpeg")]
    public async Task AdjustVolume_MutesAudioWithoutReencodingVideo_AndSupportsAudioOnly()
    {
        var source = await CreateClip();
        var muted = await _nodes.AdjustVolume(source, 0);
        var info = await _nodes.ReadMediaInfo(muted);
        Assert.AreEqual("ffv1", (string?)info["videoCodec"]);
        Assert.AreEqual("aac", (string?)info["audioCodec"]);
        var samples = await RunFfmpeg("-i", muted, "-map", "0:a:0", "-f", "s16le", "pipe:1");
        Assert.IsTrue(samples.Length > 0 && samples.All(value => value == 0));

        var audio = await _basic.ExtractAudio(source);
        var louder = await _nodes.AdjustVolume(audio, 200);
        Assert.AreEqual(".m4a", Path.GetExtension(louder));
        Assert.IsNull((await _nodes.ReadMediaInfo(louder))["videoCodec"]);
        var pcm = await RunFfmpeg("-i", louder, "-f", "s16le", "pipe:1");
        // The sine source has a peak of 4095. Allow for lossy AAC and encoder delay.
        var rms = Math.Sqrt(Enumerable.Range(0, pcm.Length / 2).Average(i => Math.Pow(BitConverter.ToInt16(pcm, i * 2), 2)));
        Assert.AreEqual(5792d, rms, 600d);
    }

    [TestMethod]
    [TestCategory("Ffmpeg")]
    public async Task FlipVideo_BothAxes_ReflectFirstFrameAndKeepAudio()
    {
        var source = await CreateClip();
        var original = await FirstFrame(source);
        foreach (var horizontal in new[] { true, false })
        {
            var output = await _nodes.FlipVideo(source, horizontal);
            Assert.AreEqual("aac", (string?)(await _nodes.ReadMediaInfo(output))["audioCodec"]);
            var flipped = await FirstFrame(output);
            Assert.AreEqual(160 * 96, flipped.Length);
            var error = Enumerable.Range(0, flipped.Length).Average(i =>
            {
                var x = i % 160;
                var y = i / 160;
                var other = horizontal ? y * 160 + (159 - x) : (95 - y) * 160 + x;
                return Math.Abs(flipped[i] - original[other]);
            });
            Assert.IsTrue(error < 8, $"Mean pixel error: {error}");
        }

        static Task<byte[]> FirstFrame(string path) =>
            RunFfmpeg("-i", path, "-frames:v", "1", "-pix_fmt", "gray", "-f", "rawvideo", "pipe:1");
    }

    [TestMethod]
    [TestCategory("Ffmpeg")]
    public async Task ApplyFilters_ComposesBothChains_RequiresOnlyRequestedStreams()
    {
        var source = await CreateClip();
        var output = await _nodes.ApplyFilters(source, "crop:0:0:120:64,rotate:90,color:-10:120:80,flip",
            "bass:-3,treble:2,volume:0");
        var info = await _nodes.ReadMediaInfo(output);
        Assert.AreEqual("64x120", (string?)info["resolution"]);
        Assert.AreEqual("h264", (string?)info["videoCodec"]);
        var samples = await RunFfmpeg("-i", output, "-map", "0:a:0", "-f", "s16le", "pipe:1");
        Assert.IsTrue(samples.Length > 0 && samples.All(value => value == 0));
        var audioOnly = await _nodes.ApplyFilters(source, audioFilters: "highpass:80,volume:120");
        Assert.AreEqual("ffv1", (string?)(await _nodes.ReadMediaInfo(audioOnly))["videoCodec"]);
        var silent = await _basic.RemoveAudio(source);
        var videoOnly = await _nodes.ApplyFilters(silent, "mirror,gray");
        Assert.IsNull((await _nodes.ReadMediaInfo(videoOnly))["audioCodec"]);
        await Assert.ThrowsAsync<InvalidDataException>(() => _nodes.ApplyFilters(silent, "gray", "volume:50"));
    }

    [TestMethod]
    [TestCategory("Ffmpeg")]
    public async Task EncodeVideo_OrderedFilterChain_ExportsSelectedCodecAndRate()
    {
        var source = await CreateClip();
        var result = await _nodes.EncodeVideo(source, VideoEncoder.VP9, 500, 10, 5,
            filters: "crop:0:0:120:64, rotate:90, mirror,gray,blur:2");
        var info = await _nodes.ReadMediaInfo(result);
        Assert.AreEqual("vp9", (string?)info["videoCodec"]);
        Assert.AreEqual("opus", (string?)info["audioCodec"]);
        Assert.AreEqual(64, (int)info["width"]!);
        Assert.AreEqual(120, (int)info["height"]!);
        Assert.AreEqual(10d, (double)info["fps"]!, 0.01);
        var silent = await _nodes.EncodeVideo(source, keepAudio: false, filters: "flip,invert");
        var faded = await _nodes.FadeVideo(silent, 0, 0.2);
        Assert.IsNull((await _nodes.ReadMediaInfo(faded))["audioCodec"]);
    }

    [TestMethod]
    [TestCategory("Ffmpeg")]
    public async Task AudioNodes_JoinFadeAndEncode_ExposeNumericPropertiesAndNoVideo()
    {
        var source = await CreateClip();
        var wav = await _nodes.EncodeAudio(source, AudioFormat.WAV, sampleRate: 44100, channels: 1,
            filters: "highpass:80,lowpass:10000,volume:50");
        var info = await _nodes.ReadMediaInfo(wav);
        Assert.AreEqual(44100, (int)info["sampleRate"]!);
        Assert.AreEqual(1, (int)info["channels"]!);
        Assert.IsNull(info["fps"]);
        Assert.IsNull(info["resolution"]);
        var joined = await _nodes.ConcatAudio(wav, source, AudioFormat.FLAC);
        var faded = await _nodes.FadeAudio(joined, 0.2, 0.3, AudioFormat.WAV);
        var combined = await _nodes.ReadMediaInfo(faded);
        Assert.AreEqual(2d, (double)combined["duration"]!, 0.05);
        Assert.AreEqual(2, (int)combined["channels"]!);
        Assert.AreEqual(48000, (int)combined["sampleRate"]!);
        var fast = await _nodes.ChangeAudioSpeed(faded, 250, AudioFormat.WAV);
        Assert.AreEqual(0.8, await _basic.ReadDuration(fast), 0.08);
        await Assert.ThrowsAsync<ArgumentException>(() => _nodes.FadeAudio(wav, 0.75, 0.75));
    }

    [TestMethod]
    [TestCategory("Ffmpeg")]
    public async Task Frames_LimitAndSampleInSeparateFolders_RejectUnsafeInputsAndCleanUpFailures()
    {
        var source = await CreateClip();
        var output = Path.Combine(_directory, "frames 100% & more");
        var frames = await _nodes.ExtractFrames(source, 0.1, 0.5, maxFrames: 3, outputDirectory: output);
        var sampled = await _nodes.ExtractFrames(source, 0, 1, fps: 5, outputDirectory: output);
        Assert.AreEqual(5, sampled.Count);
        Assert.AreNotEqual(Path.GetDirectoryName(frames[0]), Path.GetDirectoryName(sampled[0]));
        CollectionAssert.AreEqual(new[] { "000001.png", "000002.png", "000003.png" },
            frames.Select(path => Path.GetFileName(path)).ToArray());
        Assert.IsTrue(frames.Concat(sampled).All(File.Exists));
        await Assert.ThrowsAsync<InvalidDataException>(() => _nodes.ExtractFrames(source, 100, outputDirectory: output));
        foreach (var path in new[] { "https://example.invalid/image.png", "pipe:0", @"\\server\share\mark.png", source + ":stream" })
        {
            await Assert.ThrowsAsync<ArgumentException>(() => _nodes.WatermarkVideo(source, path));
            await Assert.ThrowsAsync<ArgumentException>(() => _nodes.ConcatAudio(source, path));
        }
        var playlist = Path.Combine(_directory, "mark.png");
        await File.WriteAllTextAsync(playlist, "ffconcat version 1.0\nfile clip.mkv\n");
        await Assert.ThrowsAsync<InvalidDataException>(() => _nodes.WatermarkVideo(source, playlist, outputDirectory: output));
        Assert.AreEqual(2, Directory.GetFileSystemEntries(output).Length);
    }

    private async Task<string> CreateClip()
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("Bundled FFmpeg requires Windows.");
        var tools = new Ffmpeg(FfmpegTestAssets.ToolDirectory);
        if (!tools.HasRequiredFiles) Assert.Inconclusive("Bundled FFmpeg unavailable: " + tools.ToolDirectory);
        _tools.SetValue(null, tools);
        var source = Path.Combine(_directory, "clip.mkv");
        await RunFfmpeg("-f", "lavfi", "-i", "testsrc2=size=160x96:rate=20",
            "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000", "-t", "1", "-c:v", "ffv1", "-c:a", "pcm_s16le", source);
        return source;
    }

    private static async Task<byte[]> RunFfmpeg(params string[] arguments)
    {
        var start = new ProcessStartInfo(Path.Combine(FfmpegTestAssets.ToolDirectory, "ffmpeg.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true,
            ArgumentList = { "-v", "error", "-nostdin", "-n" }
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync();
        using var output = new MemoryStream();
        await process.StandardOutput.BaseStream.CopyToAsync(output);
        await process.WaitForExitAsync();
        Assert.AreEqual(0, process.ExitCode, await errors);
        return output.ToArray();
    }
}
