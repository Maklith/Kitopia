using System;
using System.ComponentModel.DataAnnotations;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using KitopiaEx.VideoCompression;
using PluginCore.CustomScenario.Attribute.Scenario;
using PluginCore.Localization;
using static KitopiaEx.CustomScenarioMethods.FfmpegNodes;

namespace KitopiaEx.CustomScenarioMethods;

public enum VideoEncoder { H264, VP9 }

[ScenarioMethodCategory("lang.kitopiaex.ffmpeg.category")]
[RequiresPlugin("kitopiaffmpeg")]
public sealed class AdvancedMediaNodes
{
    private const string X = "x=lang.kitopiaex.ffmpeg.x";
    private const string Y = "y=lang.kitopiaex.ffmpeg.y";
    private const string Speed = "speedPercent=lang.kitopiaex.ffmpeg.speed";
    private const string FadeIn = "fadeInSeconds=lang.kitopiaex.ffmpeg.fade_in";
    private const string FadeOut = "fadeOutSeconds=lang.kitopiaex.ffmpeg.fade_out";

    [ScenarioMethod("lang.kitopiaex.ffmpeg.crop_video", Input, X, Y, "width=lang.kitopiaex.ffmpeg.width",
        "height=lang.kitopiaex.ffmpeg.height", VideoRate, DirectoryLabel, Output, Id = "ffmpeg.crop_video")]
    public Task<string> CropVideo([SelfInput, Required] string inputPath = "", [SelfInput] int x = 0, [SelfInput] int y = 0,
        [SelfInput] int width = 640, [SelfInput] int height = 360, [SelfInput] int bitrateKbps = 4000,
        [SelfInput] string outputDirectory = "", CancellationToken ct = default) =>
        Export(inputPath, outputDirectory, "cropped", ".mp4", ["-map", "0:V:0", "-map", "0:a:0?", "-vf",
            Crop(x, y, width, height), .. H264(bitrateKbps)], ct);

    [ScenarioMethod("lang.kitopiaex.ffmpeg.rotate_video", Input, "degrees=lang.kitopiaex.ffmpeg.rotation",
        VideoRate, DirectoryLabel, Output, Id = "ffmpeg.rotate_video")]
    public Task<string> RotateVideo([SelfInput, Required] string inputPath = "", [SelfInput] int degrees = 90,
        [SelfInput] int bitrateKbps = 4000, [SelfInput] string outputDirectory = "", CancellationToken ct = default) =>
        Export(inputPath, outputDirectory, "rotated", ".mp4", ["-map", "0:V:0", "-map", "0:a:0?", "-vf",
            Rotate(degrees) + "," + EvenSize, .. H264(bitrateKbps)], ct);

    [ScenarioMethod("lang.kitopiaex.ffmpeg.flip_video", Input, "horizontal=lang.kitopiaex.ffmpeg.horizontal",
        VideoRate, DirectoryLabel, Output, Id = "ffmpeg.flip_video")]
    public Task<string> FlipVideo([SelfInput, Required] string inputPath = "", [SelfInput] bool horizontal = true,
        [SelfInput] int bitrateKbps = 4000, [SelfInput] string outputDirectory = "", CancellationToken ct = default) =>
        Export(inputPath, outputDirectory, "flipped", ".mp4", ["-map", "0:V:0", "-map", "0:a:0?", "-vf",
            (horizontal ? "hflip," : "vflip,") + EvenSize, .. H264(bitrateKbps)], ct);

    [ScenarioMethod("lang.kitopiaex.ffmpeg.speed_video", Input, Speed, VideoRate, DirectoryLabel, Output,
        Id = "ffmpeg.speed_video")]
    public Task<string> ChangeVideoSpeed([SelfInput, Required] string inputPath = "", [SelfInput] int speedPercent = 150,
        [SelfInput] int bitrateKbps = 4000, [SelfInput] string outputDirectory = "", CancellationToken ct = default) =>
        Export(inputPath, outputDirectory, "speed", ".mp4", ["-map", "0:V:0", "-map", "0:a:0?", "-vf",
            $"setpts=(PTS-STARTPTS)*100/{Range(speedPercent, 25, 400)},{EvenSize}", "-fps_mode:v", "cfr",
            "-af", "asetpts=PTS-STARTPTS," + Tempo(speedPercent), .. H264(bitrateKbps)], ct);

    [ScenarioMethod("lang.kitopiaex.ffmpeg.watermark", Input, "watermarkPath=lang.kitopiaex.ffmpeg.watermark_path",
        X, Y, VideoRate, DirectoryLabel, Output, Id = "ffmpeg.watermark")]
    public Task<string> WatermarkVideo([SelfInput, Required] string inputPath = "", [SelfInput, Required] string watermarkPath = "",
        [SelfInput] int x = 0, [SelfInput] int y = 0, [SelfInput] int bitrateKbps = 4000,
        [SelfInput] string outputDirectory = "", CancellationToken ct = default) =>
        Export(inputPath, outputDirectory, "watermarked", ".mp4", ["-filter_complex",
            $"[1:v:0]trim=end_frame=1,setpts=PTS-STARTPTS[mark];[0:V:0][mark]overlay={Range(x, 0, 16384)}:{Range(y, 0, 16384)}:repeatlast=1,{EvenSize}[out]",
            "-map", "[out]", "-map", "0:a:0?", .. H264(bitrateKbps)], ct, watermarkPath);

    [ScenarioMethod("lang.kitopiaex.ffmpeg.frames", Input, Start, Duration, "fps=lang.kitopiaex.ffmpeg.frame_fps",
        "maxFrames=lang.kitopiaex.ffmpeg.max_frames", DirectoryLabel, "return=lang.kitopiaex.ffmpeg.paths",
        Id = "ffmpeg.frames")]
    public async Task<IReadOnlyList<string>> ExtractFrames([SelfInput, Required] string inputPath = "",
        [SelfInput] double startSeconds = 0, [SelfInput] double durationSeconds = 3, [SelfInput] int fps = 0,
        [SelfInput] int maxFrames = 100, [SelfInput] string outputDirectory = "", CancellationToken ct = default)
    {
        Range(fps, 0, 60);
        Range(maxFrames, 1, 1000);
        var (_, directory, tools, args) = PrepareExport(inputPath, outputDirectory, ct,
            startSeconds: startSeconds, durationSeconds: durationSeconds);
        var folder = Path.Combine(directory, $"frames-{Guid.NewGuid():N}");
        // Escape literal percent signs in the parent path. Only the generated filename is an image2 pattern.
        var pattern = Path.Combine(folder.Replace("%", "%%"), "%06d.png");
        if (System.Text.Encoding.UTF8.GetByteCount(pattern) >= 1024) throw new PathTooLongException();
        args.AddRange(["-map", "0:V:0", "-fps_mode:v", "passthrough", "-frames:v", maxFrames.ToString(CultureInfo.InvariantCulture)]);
        if (fps != 0) args.AddRange(["-vf", $"fps={fps}"]);
        args.AddRange(["-c:v", "png", "-f", "image2", "-n", pattern]);
        Directory.CreateDirectory(folder);
        try
        {
            await new VideoCompressor(tools.ToolDirectory).RunToolAsync("ffmpeg", args, null, ct).ConfigureAwait(false);
            var frames = Directory.GetFiles(folder, "*.png");
            if (frames.Length == 0 || frames.Any(path => new FileInfo(path).Length == 0))
                throw new InvalidDataException(Lang.Get("lang.kitopiaex.ffmpeg.empty"));
            Array.Sort(frames, StringComparer.Ordinal);
            ct.ThrowIfCancellationRequested();
            return frames;
        }
        catch
        {
            Directory.Delete(folder, true);
            throw;
        }
    }

    [ScenarioMethod("lang.kitopiaex.ffmpeg.concat_audio", Input, "secondPath=lang.kitopiaex.ffmpeg.second_audio",
        Format, AudioRate, DirectoryLabel, Output, Id = "ffmpeg.concat_audio")]
    public Task<string> ConcatAudio([SelfInput, Required] string inputPath = "", [SelfInput, Required] string secondPath = "",
        [SelfInput] AudioFormat format = AudioFormat.M4A, [SelfInput] int bitrateKbps = 192,
        [SelfInput] string outputDirectory = "", CancellationToken ct = default)
    {
        const string normalize = "aformat=sample_rates=48000:channel_layouts=stereo,asetpts=PTS-STARTPTS";
        return Export(inputPath, outputDirectory, "joined", AudioExtension(format), ["-filter_complex",
            $"[0:a:0]{normalize}[a];[1:a:0]{normalize}[b];[a][b]concat=n=2:v=0:a=1[out]", "-map", "[out]",
            .. AudioEncoder(format, bitrateKbps)], ct, secondPath);
    }

    [ScenarioMethod("lang.kitopiaex.ffmpeg.adjust_volume", Input, Gain, AudioRate, DirectoryLabel, Output,
        Id = "ffmpeg.adjust_volume")]
    public Task<string> AdjustVolume([SelfInput, Required] string inputPath = "", [SelfInput] int volumePercent = 100,
        [SelfInput] int bitrateKbps = 192, [SelfInput] string outputDirectory = "", CancellationToken ct = default) =>
        FilterAudioTrack(inputPath, outputDirectory, Volume(volumePercent), bitrateKbps, ct);

    [ScenarioMethod("lang.kitopiaex.ffmpeg.speed_audio", Input, Speed, Format, AudioRate, DirectoryLabel, Output,
        Id = "ffmpeg.speed_audio")]
    public Task<string> ChangeAudioSpeed([SelfInput, Required] string inputPath = "", [SelfInput] int speedPercent = 150,
        [SelfInput] AudioFormat format = AudioFormat.M4A, [SelfInput] int bitrateKbps = 192,
        [SelfInput] string outputDirectory = "", CancellationToken ct = default) =>
        Export(inputPath, outputDirectory, "tempo", AudioExtension(format), ["-map", "0:a:0", "-af",
            Tempo(speedPercent), .. AudioEncoder(format, bitrateKbps)], ct);

    [ScenarioMethod("lang.kitopiaex.ffmpeg.fade_audio", Input, FadeIn, FadeOut, Format, AudioRate, DirectoryLabel,
        Output, Id = "ffmpeg.fade_audio")]
    public async Task<string> FadeAudio([SelfInput, Required] string inputPath = "", [SelfInput] double fadeInSeconds = 0.25,
        [SelfInput] double fadeOutSeconds = 0.25, [SelfInput] AudioFormat format = AudioFormat.M4A,
        [SelfInput] int bitrateKbps = 192, [SelfInput] string outputDirectory = "", CancellationToken ct = default)
    {
        var encoder = AudioEncoder(format, bitrateKbps);
        var filters = await Fades(inputPath, outputDirectory, fadeInSeconds, fadeOutSeconds, true, ct).ConfigureAwait(false);
        return await Export(inputPath, outputDirectory, "faded", AudioExtension(format), ["-map", "0:a:0", "-af",
            filters, .. encoder], ct).ConfigureAwait(false);
    }

    [ScenarioMethod("lang.kitopiaex.ffmpeg.fade_video", Input, FadeIn, FadeOut, VideoRate, DirectoryLabel, Output,
        Id = "ffmpeg.fade_video")]
    public async Task<string> FadeVideo([SelfInput, Required] string inputPath = "", [SelfInput] double fadeInSeconds = 0.25,
        [SelfInput] double fadeOutSeconds = 0.25, [SelfInput] int bitrateKbps = 4000,
        [SelfInput] string outputDirectory = "", CancellationToken ct = default)
    {
        var encoder = H264(bitrateKbps);
        var filters = await Fades(inputPath, outputDirectory, fadeInSeconds, fadeOutSeconds, false, ct).ConfigureAwait(false);
        return await Export(inputPath, outputDirectory, "faded", ".mp4", ["-map", "0:V:0", "-map", "0:a:0?",
            "-vf", filters + "," + EvenSize, .. encoder], ct).ConfigureAwait(false);
    }

    [ScenarioMethod("lang.kitopiaex.ffmpeg.apply_filters", Input, "videoFilters=lang.kitopiaex.ffmpeg.video_filters",
        "audioFilters=lang.kitopiaex.ffmpeg.audio_filters", VideoRate, "audioKbps=lang.kitopiaex.ffmpeg.audio_rate",
        DirectoryLabel, Output, Id = "ffmpeg.apply_filters")]
    public Task<string> ApplyFilters([SelfInput, Required] string inputPath = "", [SelfInput] string videoFilters = "",
        [SelfInput] string audioFilters = "", [SelfInput] int bitrateKbps = 4000, [SelfInput] int audioKbps = 192,
        [SelfInput] string outputDirectory = "", CancellationToken ct = default)
    {
        var video = FilterChain(videoFilters, false);
        // A tempo change on the audio track alone would break A/V sync.
        var audio = FilterChain(audioFilters, true, allowTempo: false);
        if (video.Count == 0)
        {
            if (audio.Count == 0) throw new ArgumentException(Lang.Get("lang.kitopiaex.ffmpeg.empty_filters"));
            return FilterAudioTrack(inputPath, outputDirectory, string.Join(",", audio), audioKbps, ct);
        }

        video.Add(EvenSize);
        List<string> args = ["-map", "0:V:0", "-vf", string.Join(",", video)];
        if (audio.Count == 0) args.AddRange(["-map", "0:a:0?"]);
        else args.AddRange(["-map", "0:a:0", "-af", string.Join(",", audio)]);
        args.AddRange(H264(bitrateKbps, audioKbps));
        return Export(inputPath, outputDirectory, "filtered", ".mp4", args, ct);
    }

    [ScenarioMethod("lang.kitopiaex.ffmpeg.encode_video", Input, "encoder=lang.kitopiaex.video_compression.codec",
        VideoRate, "fps=lang.kitopiaex.ffmpeg.frame_fps", "keyInterval=lang.kitopiaex.ffmpeg.gop",
        "keepAudio=lang.kitopiaex.video_compression.keep_audio", "audioKbps=lang.kitopiaex.ffmpeg.audio_rate",
        "filters=lang.kitopiaex.ffmpeg.video_filters", DirectoryLabel, Output, Id = "ffmpeg.encode_video")]
    public Task<string> EncodeVideo([SelfInput, Required] string inputPath = "", [SelfInput] VideoEncoder encoder = VideoEncoder.H264,
        [SelfInput] int bitrateKbps = 4000, [SelfInput] int fps = 0, [SelfInput] int keyInterval = 60,
        [SelfInput] bool keepAudio = true, [SelfInput] int audioKbps = 192, [SelfInput] string filters = "",
        [SelfInput] string outputDirectory = "", CancellationToken ct = default)
    {
        var chain = FilterChain(filters, false);
        if (Range(fps, 0, 60) != 0) chain.Add($"fps={fps}");
        chain.Add(EvenSize);
        List<string> args = ["-map", "0:V:0", "-vf", string.Join(",", chain), "-g",
            Range(keyInterval, 1, 600).ToString(CultureInfo.InvariantCulture)];
        if (keepAudio) args.AddRange(["-map", "0:a:0?"]);
        else args.Add("-an");
        switch (encoder)
        {
            case VideoEncoder.H264:
                args.AddRange(H264(bitrateKbps, audioKbps));
                break;
            case VideoEncoder.VP9:
                args.AddRange(["-c:v", "libvpx-vp9", "-pix_fmt", "yuv420p", "-deadline", "good", "-cpu-used", "4",
                    "-row-mt", "1", "-b:v", Range(bitrateKbps, 64, 100000) + "k", .. AudioEncoder(AudioFormat.Opus, audioKbps)]);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(encoder));
        }
        return Export(inputPath, outputDirectory, "encoded", encoder == VideoEncoder.H264 ? ".mp4" : ".webm", args, ct);
    }

    [ScenarioMethod("lang.kitopiaex.ffmpeg.encode_audio", Input, Format, AudioRate,
        "sampleRate=lang.kitopiaex.ffmpeg.sample_rate", "channels=lang.kitopiaex.ffmpeg.channels",
        "filters=lang.kitopiaex.ffmpeg.audio_filters", DirectoryLabel, Output, Id = "ffmpeg.encode_audio")]
    public Task<string> EncodeAudio([SelfInput, Required] string inputPath = "", [SelfInput] AudioFormat format = AudioFormat.M4A,
        [SelfInput] int bitrateKbps = 192, [SelfInput] int sampleRate = 48000, [SelfInput] int channels = 2,
        [SelfInput] string filters = "", [SelfInput] string outputDirectory = "", CancellationToken ct = default)
    {
        if (sampleRate is not (32000 or 44100 or 48000) || (format == AudioFormat.Opus && sampleRate != 48000))
            throw new ArgumentOutOfRangeException(nameof(sampleRate));
        var chain = FilterChain(filters, true);
        List<string> args = ["-map", "0:a:0", "-ar", sampleRate.ToString(CultureInfo.InvariantCulture), "-ac",
            Range(channels, 1, 2).ToString(CultureInfo.InvariantCulture), .. AudioEncoder(format, bitrateKbps)];
        if (chain.Count > 0) args.AddRange(["-af", string.Join(",", chain)]);
        return Export(inputPath, outputDirectory, "encoded", AudioExtension(format), args, ct);
    }

    [ScenarioMethod("lang.kitopiaex.ffmpeg.media_info", Input, "return=lang.kitopiaex.utility.dictionary",
        Id = "ffmpeg.media_info")]
    public async Task<Dictionary<string, object?>> ReadMediaInfo([SelfInput, Required] string inputPath = "",
        CancellationToken ct = default)
    {
        var (source, _, tools) = Prepare(inputPath, "", ct);
        using var json = JsonDocument.Parse(await Probe(tools, source, ct).ConfigureAwait(false));
        var root = json.RootElement;
        var video = FirstStream(root, false);
        var audio = FirstStream(root, true);
        var width = Integer(video, "width");
        var height = Integer(video, "height");
        return new()
        {
            ["width"] = width, ["height"] = height,
            ["resolution"] = width.HasValue && height.HasValue ? $"{width}x{height}" : null,
            ["fps"] = FrameRate(video, "avg_frame_rate") ?? FrameRate(video, "r_frame_rate"),
            ["videoCodec"] = Text(video, "codec_name"), ["audioCodec"] = Text(audio, "codec_name"),
            ["sampleRate"] = Integer(audio, "sample_rate"), ["channels"] = Integer(audio, "channels"),
            ["duration"] = Seconds(root.GetProperty("format"))
        };
    }

    private static JsonElement FirstStream(JsonElement root, bool audio) =>
        root.GetProperty("streams").EnumerateArray().FirstOrDefault(stream =>
            Text(stream, "codec_type") == (audio ? "audio" : "video") &&
            (audio || !stream.TryGetProperty("disposition", out var flags) ||
                (Integer(flags, "attached_pic") != 1 && Integer(flags, "timed_thumbnails") != 1 &&
                 Integer(flags, "still_image") != 1)));

    private static string? Text(JsonElement stream, string key) =>
        stream.ValueKind == JsonValueKind.Object && stream.TryGetProperty(key, out var value) ? value.ToString() : null;

    private static int? Integer(JsonElement stream, string key) =>
        int.TryParse(Text(stream, key), CultureInfo.InvariantCulture, out var value) ? value : null;

    private static double? Seconds(JsonElement stream) =>
        double.TryParse(Text(stream, "duration"), CultureInfo.InvariantCulture, out var value) &&
        double.IsFinite(value) && value >= 0 ? value : null;

    private static double? FrameRate(JsonElement video, string key) =>
        Text(video, key)?.Split("/") is [var numerator, var denominator] &&
        int.TryParse(numerator, CultureInfo.InvariantCulture, out var n) && n > 0 &&
        int.TryParse(denominator, CultureInfo.InvariantCulture, out var d) && d > 0 ? (double)n / d : null;

    private static async Task<string> FilterAudioTrack(string inputPath, string outputDirectory, string filter,
        int bitrateKbps, CancellationToken ct)
    {
        var encoder = AudioEncoder(AudioFormat.M4A, bitrateKbps);
        var (source, _, tools) = Prepare(inputPath, outputDirectory, ct);
        using var json = JsonDocument.Parse(await Probe(tools, source, ct).ConfigureAwait(false));
        var hasVideo = FirstStream(json.RootElement, false).ValueKind == JsonValueKind.Object;
        List<string> args = [];
        if (hasVideo) args.AddRange(["-map", "0:V:0", "-c:v", "copy"]);
        args.AddRange(["-map", "0:a:0", "-af", filter, .. encoder]);
        return await Export(inputPath, outputDirectory, "filtered", hasVideo ? ".mkv" : ".m4a", args, ct)
            .ConfigureAwait(false);
    }

    private static async Task<string> Fades(string inputPath, string outputDirectory, double fadeInSeconds,
        double fadeOutSeconds, bool audio, CancellationToken ct)
    {
        if (!double.IsFinite(fadeInSeconds) || fadeInSeconds is < 0 or > 8640000 || fadeInSeconds is > 0 and < 0.001)
            throw new ArgumentOutOfRangeException(nameof(fadeInSeconds));
        if (!double.IsFinite(fadeOutSeconds) || fadeOutSeconds is < 0 or > 8640000 || fadeOutSeconds is > 0 and < 0.001)
            throw new ArgumentOutOfRangeException(nameof(fadeOutSeconds));
        if (fadeInSeconds + fadeOutSeconds == 0) throw new ArgumentException(Lang.Get("lang.kitopiaex.ffmpeg.fade_range"));
        var (source, _, tools) = Prepare(inputPath, outputDirectory, ct);
        using var json = JsonDocument.Parse(await Probe(tools, source, ct).ConfigureAwait(false));
        var root = json.RootElement;
        var duration = Seconds(FirstStream(root, audio)) ?? Seconds(root.GetProperty("format"))
            ?? throw new InvalidDataException(Lang.Get("lang.kitopiaex.ffmpeg.no_duration"));
        if (fadeInSeconds + fadeOutSeconds > duration + 0.000001)
            throw new ArgumentException(Lang.Get("lang.kitopiaex.ffmpeg.fade_range"));
        var prefix = audio ? "a" : "";
        var chain = prefix + "setpts=PTS-STARTPTS";
        if (fadeInSeconds > 0) chain += FormattableString.Invariant($",{prefix}fade=t=in:d={fadeInSeconds:0.######}");
        if (fadeOutSeconds > 0)
            chain += FormattableString.Invariant($",{prefix}fade=t=out:st={Math.Max(0, duration - fadeOutSeconds):0.######}:d={fadeOutSeconds:0.######}");
        return chain;
    }

    private static string Rotate(int degrees) => degrees switch
    {
        90 => "transpose=clock",
        180 => "hflip,vflip",
        270 => "transpose=cclock",
        _ => throw new ArgumentOutOfRangeException(nameof(degrees))
    };

    private static string Crop(int x, int y, int width, int height)
    {
        if (Range(width, 16, 4096) % 2 != 0 || Range(height, 16, 4096) % 2 != 0)
            throw new ArgumentException(Lang.Get("lang.kitopiaex.ffmpeg.even"));
        return $"crop={width}:{height}:{Range(x, 0, 16384)}:{Range(y, 0, 16384)}:exact=1";
    }

    private static string Tempo(int percent)
    {
        // Stay in the 0.5-2 range per stage to avoid skipping samples at high speeds.
        var speed = Range(percent, 25, 400) / 100d;
        if (speed < 0.5) return FormattableString.Invariant($"atempo=0.5,atempo={speed * 2}");
        if (speed > 2) return FormattableString.Invariant($"atempo=2,atempo={speed / 2}");
        return FormattableString.Invariant($"atempo={speed}");
    }

    private static List<string> FilterChain(string filters, bool audio, bool allowTempo = true)
    {
        static ArgumentException Invalid() => new(Lang.Get("lang.kitopiaex.ffmpeg.invalid_filter"), "filters");
        static int Number(string text) => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture,
            out var value) ? value : throw Invalid();

        static int SignedNumber(string text) => text.StartsWith("-", StringComparison.Ordinal)
            ? -Number(text[1..]) : Number(text);

        if (filters is null || filters.Length > 512 || filters.Contains("\0", StringComparison.Ordinal)) throw Invalid();
        List<string> chain = [];
        if (string.IsNullOrWhiteSpace(filters)) return chain;
        var hasTempo = false;
        foreach (var token in filters.Split(",", StringSplitOptions.TrimEntries))
        {
            if (chain.Count >= 16) throw Invalid();
            // Never forward token text to FFmpeg. Emit only fixed fragments and validated numbers.
            var parts = token.Split(":");
            if (audio && parts[0] == "tempo")
            {
                if (!allowTempo || hasTempo) throw Invalid();
                hasTempo = true;
            }
            chain.Add(audio ? parts switch
            {
                ["volume", var gain] => Volume(Number(gain)),
                ["tempo", var speed] => Tempo(Number(speed)),
                ["lowpass", var hz] => $"lowpass=f={Range(Number(hz), 20, 15000)}",
                ["highpass", var hz] => $"highpass=f={Range(Number(hz), 20, 15000)}",
                ["bass", var db] => FormattableString.Invariant($"bass=g={Range(SignedNumber(db), -20, 20)}"),
                ["treble", var db] => FormattableString.Invariant($"treble=g={Range(SignedNumber(db), -20, 20)}"),
                ["normalize"] => NormalizeAudio,
                _ => throw Invalid()
            } : parts switch
            {
                ["mirror"] => "hflip",
                ["flip"] => "vflip",
                ["gray"] => "hue=s=0",
                ["invert"] => "negate",
                ["blur", var sigma] => $"gblur=sigma={Range(Number(sigma), 1, 50)}",
                ["color", var brightness, var contrast, var saturation] =>
                    ColorFilter(SignedNumber(brightness), Number(contrast), Number(saturation)),
                ["rotate", var angle] => Rotate(Number(angle)),
                ["crop", var x, var y, var w, var h] => Crop(Number(x), Number(y), Number(w), Number(h)),
                _ => throw Invalid()
            });
        }
        return chain;
    }
}
