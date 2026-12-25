using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Features.Services.Plugin;
using KitopiaEx.CustomScenarioMethods;
using KitopiaEx.ImageCompression;
using KitopiaEx.VideoCompression;
using KitopiaTest.Services;
using Microsoft.Extensions.DependencyInjection;
using OpenCvSharp;
using PluginCore;
using PluginCore.CustomScenario;
using PluginCore.CustomScenario.Attribute.Scenario;
using PluginCore.Media;
using ExtensionPlugin = KitopiaEx.KitopiaEx;

namespace KitopiaTest.CustomScenario;

[TestClass]
[DoNotParallelize]
public sealed class FfmpegNodeTests
{
    private readonly FfmpegNodes _nodes = new();
    private readonly ExtensionPlugin _plugin = new();
    private readonly Ffmpeg? _previous = ExtensionPlugin.Ffmpeg;
    public TestContext TestContext { get; set; } = null!;
    private string _directory = null!;
    private ServiceProvider? _provider;

    [TestInitialize]
    public void Initialize()
    {
        _directory = Path.Combine(TestContext.TestRunDirectory!, "Kitopia media " + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    [TestCleanup]
    public void Cleanup()
    {
        typeof(ExtensionPlugin).GetProperty(nameof(ExtensionPlugin.Ffmpeg))!.SetValue(null, _previous);
        _provider?.Dispose();
        Directory.Delete(_directory, true);
    }

    [TestMethod]
    public void Nodes_DeclareStableIdsEditableDefaultsAndLocalizedDescriptions()
    {
        var type = typeof(FfmpegNodes);
        var ids = new HashSet<string>();
        var keys = new HashSet<string> { type.GetCustomAttribute<ScenarioMethodCategoryAttribute>()!.Name };
        foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
        {
            var node = method.GetCustomAttribute<ScenarioMethodAttribute>();
            Assert.IsNotNull(node);
            Assert.IsNotNull(node.Id);
            Assert.IsTrue(ids.Add(node.Id), node.Id);
            Assert.AreEqual("lang.kitopiaex." + node.Id, node.Name);
            keys.Add(node.Name);
            keys.Add(node.Name + ".description");
            keys.Add(node.GetParameterName("return"));
            var parameters = method.GetParameters();
            Assert.AreEqual(typeof(CancellationToken), parameters[^1].ParameterType);
            foreach (var parameter in parameters[..^1])
            {
                keys.Add(node.GetParameterName(parameter.Name));
                if (parameter.Position == 0 && node.Id is "ffmpeg.compress_picture" or "ffmpeg.compress_images" or "ffmpeg.compress_videos")
                {
                    Assert.AreEqual(node.Id == "ffmpeg.compress_picture" ? typeof(ScreenCaptureResult) : typeof(IReadOnlyList<string>),
                        parameter.ParameterType);
                    Assert.IsFalse(parameter.IsDefined(typeof(SelfInput)));
                    continue;
                }
                Assert.IsTrue(parameter.IsDefined(typeof(SelfInput)), parameter.Name);
                Assert.IsTrue(parameter.HasDefaultValue, parameter.Name);
            }
        }
        Assert.IsTrue(ids.Contains("ffmpeg.merge_video"));
        CollectionAssert.IsSubsetOf(new[] { "ffmpeg.compress_picture", "ffmpeg.compress_images", "ffmpeg.compress_videos" }, ids.ToArray());
        foreach (var culture in new[] { "zh-CN", "en-US" })
        {
            using var stream = type.Assembly.GetManifestResourceStream($"KitopiaEx.lang.{culture}.json");
            Assert.IsNotNull(stream);
            using var dictionary = JsonDocument.Parse(stream);
            foreach (var key in keys)
                Assert.IsTrue(dictionary.RootElement.TryGetProperty(key, out var entry) &&
                    !string.IsNullOrWhiteSpace(entry.GetString()), $"{culture}: {key}");
        }
    }

    [TestMethod]
    [DataRow(nameof(FfmpegNodes.CompressImage))]
    [DataRow(nameof(FfmpegNodes.CompressImages))]
    [DataRow(nameof(FfmpegNodes.CompressPicture))]
    public void ImageNode_LegacyInputs_AppendNamingWithoutMovingExistingPorts(string methodName)
    {
        var method = typeof(FfmpegNodes).GetMethod(methodName)!;
        using var services = new ServiceCollection().AddSingleton<FfmpegNodes>().BuildServiceProvider();
        var node = new ScenarioMethod(method, new PluginLocalInfo(), method.GetCustomAttribute<ScenarioMethodAttribute>()!,
            ScenarioMethodType.PluginMethod, services).GenerateNode();
        node.Input.RemoveAt(9);
        var directory = node.Input[8];
        directory.InputObject.Value = _directory;
        ((IJsonOnDeserialized)node).OnDeserialized();
        ((IJsonOnDeserialized)node).OnDeserialized();
        Assert.HasCount(10, node.Input);
        Assert.AreSame(directory, node.Input[8]);
        Assert.AreEqual(_directory, directory.InputObject.Value);
        Assert.AreEqual("outputNameFormat", node.Input[9].BindingName);
        Assert.AreEqual("{name}_compressed", node.Input[9].InputObject.Value);
    }

    [TestMethod]
    public async Task Export_InvalidPathsAndParameters_FailBeforeStartingTools()
    {
        var input = Path.Combine(_directory, "source.mp4");
        await File.WriteAllTextAsync(input, "untouched");
        _plugin.OnOptionalDependenciesChanged(new());
        await Assert.ThrowsAsync<InvalidOperationException>(() => _nodes.ReadMetadata(input));
        foreach (var path in new[] { "https://example.invalid/clip.mp4", "pipe:0", "file:video.mp4", "relative.mp4",
                     @"\\server\share\clip.mp4", @"\\?\C:\clip.mp4", input + ":stream" })
        {
            await Assert.ThrowsAsync<ArgumentException>(() => _nodes.ReadMetadata(path));
            await Assert.ThrowsAsync<ArgumentException>(() => _nodes.ExtractFrame(input, outputDirectory: path));
        }
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _nodes.CreateGif(input, fps: 0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _nodes.TrimVideo(input, double.NaN));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _nodes.TrimAudio(input, durationSeconds: -1));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _nodes.ExtractAudio(input, 0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _nodes.ConvertAudio(input, (AudioFormat)99));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _nodes.MixAudio(input, input, secondVolumePercent: 401));
        await Assert.ThrowsAsync<ArgumentException>(() => _nodes.MergeVideo(input, input, width: 1279));
        await Assert.ThrowsAsync<OperationCanceledException>(() => _nodes.ExtractFrame(input, ct: new CancellationToken(true)));
        Assert.AreEqual("untouched", await File.ReadAllTextAsync(input));
        Assert.AreEqual(1, Directory.GetFiles(_directory).Length);
    }

    [TestMethod]
    [TestCategory("Ffmpeg")]
    public async Task CompressPicture_BorrowedImageAndFileLists_ProduceOrderedOutputsWithoutUI()
    {
        var video = await CreateClip();
        using var pixels = new Mat(64, 128, MatType.CV_8UC4, Scalar.All(255));
        var image = new ScreenCaptureResult { Source = pixels };
        var output = Path.Combine(_directory, "compressed");
        var first = await _nodes.CompressPicture(image, resizePercent: 50, outputDirectory: output);
        Assert.AreEqual(".webp", Path.GetExtension(first));
        Assert.IsFalse(pixels.IsDisposed);
        Assert.AreEqual(128, pixels.Width);
        var original = Path.GetFileNameWithoutExtension(first).Replace("_compressed", "") + ".png";
        Assert.IsFalse(File.Exists(Path.Combine(Path.GetTempPath(), original)));
        var second = await _nodes.CompressPicture(image, ImageCompressionFormat.PNG, lossless: true, outputDirectory: output,
            outputNameFormat: "截图_{width}x{height}");
        Assert.AreEqual("截图_128x64.png", Path.GetFileName(second));
        var files = await _nodes.CompressImages([first, second], ImageCompressionFormat.JPEG, outputNameFormat: "{index:000}_{name}");
        Assert.AreEqual("002_截图_128x64.jpg", Path.GetFileName(files[1]));
        Assert.AreEqual(2, files.Count);
        using var small = Cv2.ImRead(files[0]);
        using var large = Cv2.ImRead(files[1]);
        Assert.AreEqual(64, small.Width);
        Assert.AreEqual(128, large.Width);
        Assert.AreEqual(4, Directory.GetFiles(output).Length);
        await Assert.ThrowsAsync<OperationCanceledException>(() => _nodes.CompressPicture(image,
            outputDirectory: output, ct: new CancellationToken(true)));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _nodes.CompressPicture(image, quality: 0, outputDirectory: output));
        Assert.AreEqual(4, Directory.GetFiles(output).Length);
        var videos = await _nodes.CompressVideos([video], keepAudio: false, outputDirectory: output);
        using var metadata = JsonDocument.Parse(await _nodes.ReadMetadata(videos.Single()));
        Assert.AreEqual(1, metadata.RootElement.GetProperty("streams").GetArrayLength());
    }

    [TestMethod]
    [TestCategory("Ffmpeg")]
    public async Task FrameAndGif_ConcurrentExports_PreserveFilesAndSupportImageCompression()
    {
        var source = await CreateClip();
        var original = await File.ReadAllBytesAsync(source);
        var output = Path.Combine(_directory, "output & frames");
        Directory.CreateDirectory(output);
        var existing = Path.Combine(output, Path.GetFileNameWithoutExtension(source) + "_frame.png");
        await File.WriteAllTextAsync(existing, "keep");
        var frames = await Task.WhenAll(_nodes.ExtractFrame(source, 0.1, output), _nodes.ExtractFrame(source, 0.4, output));
        Assert.AreNotEqual(frames[0], frames[1]);
        Assert.AreEqual("keep", await File.ReadAllTextAsync(existing));
        Assert.AreEqual(3, Directory.GetFiles(output).Length);
        var image = await _nodes.CompressImage(frames[0], resizePercent: 50);
        using var webp = JsonDocument.Parse(await _nodes.ReadMetadata(image));
        Assert.AreEqual(80, webp.RootElement.GetProperty("streams")[0].GetProperty("width").GetInt32());
        var gif = await _nodes.CreateGif(source, 0.1, 0.5, 96, 10);
        using var animation = JsonDocument.Parse(await _nodes.ReadMetadata(gif));
        Assert.AreEqual("gif", animation.RootElement.GetProperty("streams")[0].GetProperty("codec_name").GetString());
        CollectionAssert.AreEqual(original, await File.ReadAllBytesAsync(source));
    }

    [TestMethod]
    [TestCategory("Ffmpeg")]
    public async Task VideoNodes_ConvertResizeFilterTrimAndJoin_ProduceExpectedStreamsAndDurations()
    {
        var source = await CreateClip();
        var converted = await _nodes.ConvertVideo(source, VideoCompressionFormat.MKV, VideoCompressionCodec.KeepOriginal);
        var compressed = await _nodes.CompressVideo(converted, keepAudio: false);
        using var silent = JsonDocument.Parse(await _nodes.ReadMetadata(compressed));
        Assert.AreEqual(1, silent.RootElement.GetProperty("streams").GetArrayLength());
        var small = await _nodes.ResizeVideo(source);
        using var resized = JsonDocument.Parse(await _nodes.ReadMetadata(small));
        Assert.AreEqual(80, resized.RootElement.GetProperty("streams")[0].GetProperty("width").GetInt32());
        var filtered = await _nodes.FilterVideo(source, saturation: 0, mirror: true, bitrateKbps: 500);
        var clip = await _nodes.TrimVideo(filtered, 0.2, 0.5, 500);
        Assert.AreEqual(0.5, await _nodes.ReadDuration(clip), 0.15);
        var joined = await _nodes.MergeVideo(source, small, 160, 96, bitrateKbps: 500);
        Assert.AreEqual(2.0, await _nodes.ReadDuration(joined), 0.2);
    }

    [TestMethod]
    [TestCategory("Ffmpeg")]
    public async Task AudioAndSubtitleNodes_ExtractMixReplaceAndRemux_RoundTripTracks()
    {
        var source = await CreateClip();
        var track = await _nodes.ExtractAudio(source);
        var wav = await _nodes.ConvertAudio(track, AudioFormat.WAV);
        var shortAudio = await _nodes.TrimAudio(wav, 0.1, 0.4, AudioFormat.FLAC);
        Assert.AreEqual(0.4, await _nodes.ReadDuration(shortAudio), 0.05);
        var mix = await _nodes.MixAudio(wav, shortAudio);
        var silent = await _nodes.RemoveAudio(source);
        using var video = JsonDocument.Parse(await _nodes.ReadMetadata(silent));
        Assert.AreEqual(1, video.RootElement.GetProperty("streams").GetArrayLength());
        var dubbed = await _nodes.ReplaceAudio(silent, mix);
        var subtitles = Path.Combine(_directory, "sample.srt");
        await File.WriteAllTextAsync(subtitles, "1\n00:00:00,100 --> 00:00:00,800\nHello Kitopia\n\n");
        var complete = await _nodes.AddSubtitles(dubbed, subtitles);
        using var metadata = JsonDocument.Parse(await _nodes.ReadMetadata(complete));
        CollectionAssert.AreEquivalent(new[] { "audio", "video", "subtitle" }, metadata.RootElement.GetProperty("streams")
            .EnumerateArray().Select(stream => stream.GetProperty("codec_type").GetString()).ToArray());
        StringAssert.Contains(await File.ReadAllTextAsync(await _nodes.ExtractSubtitles(complete)), "Hello Kitopia");
    }

    [TestMethod]
    [TestCategory("Ffmpeg")]
    public async Task Export_RejectedInputAndCancellation_KeepOnlyOriginalFiles()
    {
        var source = await CreateClip();
        var playlist = Path.Combine(_directory, "playlist.mp4");
        await File.WriteAllTextAsync(playlist, $"ffconcat version 1.0\nfile {Path.GetFileName(source)}\n");
        await Assert.ThrowsAsync<InvalidDataException>(() => _nodes.CompressVideo(playlist));
        await Assert.ThrowsAsync<InvalidDataException>(() => _nodes.ExtractFrame(source, 100));
        await Assert.ThrowsAsync<InvalidDataException>(() => _nodes.ExtractAudio(source, track: 2));
        using var cancellation = new CancellationTokenSource();
        var processing = _nodes.CreateGif(source, width: 1280, fps: 60, ct: cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => processing);
        CollectionAssert.AreEquivalent(new[] { source, playlist }, Directory.GetFiles(_directory));
    }

    private async Task<string> CreateClip()
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("Bundled FFmpeg requires Windows.");
        var tools = new Ffmpeg(FfmpegTestAssets.ToolDirectory);
        if (!tools.HasRequiredFiles) Assert.Inconclusive("Bundled FFmpeg unavailable: " + tools.ToolDirectory);
        _provider = new ServiceCollection().AddSingleton(tools).BuildServiceProvider();
        _plugin.OnOptionalDependenciesChanged(new() { ["kitopiaffmpeg"] = _provider });
        var source = Path.Combine(_directory, "clip.mkv");
        var start = new ProcessStartInfo(Path.Combine(tools.ToolDirectory, "ffmpeg.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true,
            ArgumentList = { "-v", "error", "-nostdin", "-n", "-f", "lavfi", "-i", "testsrc2=size=160x96:rate=20",
                "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000", "-t", "1", "-c:v", "ffv1", "-c:a", "pcm_s16le", source }
        };
        using var process = Process.Start(start)!;
        var errors = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.AreEqual(0, process.ExitCode, errors);
        return source;
    }
}
