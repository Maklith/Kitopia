using System.Globalization;
using System.Runtime.InteropServices;
using FFmpeg.AutoGen;
using PluginCore.Media;
using Silk.NET.Direct3D11;
using D3D11Texture2D = Silk.NET.Direct3D11.ID3D11Texture2D;
using D3D11Resource = Silk.NET.Direct3D11.ID3D11Resource;

namespace Kitopia.Desktop.Platform.Windows.ScreenCapture;

internal sealed unsafe class ScreenRecordingNvencEncoder : IDisposable
{
    private FileStream? _output;
    private readonly int _fps;
    private AVBufferRef* _deviceRef;
    private AVBufferRef* _framesRef;
    private AVCodecContext* _encoder;
    private AVFrame* _frame;
    private AVFrame* _lastFrame;
    private AVPacket* _packet;
    private long _nextPts;
    private bool _finished;

    public string RawPath { get; }
    public string Demuxer { get; }

        internal bool HasEncodedFrame { get; private set; }

        public ScreenRecordingNvencEncoder(Ffmpeg loader, D3D11ColorConverter converter, string codecName,
        string rawPath, int fps, int bitrateMbps, int width, int height)
    {
        _fps = fps;
        RawPath = rawPath;
        (Demuxer, var encoderName) = codecName switch
        {
            "libopenh264" => ("h264", "h264_nvenc"),
            "libkvazaar" => ("hevc", "hevc_nvenc"),
            "libsvtav1" => ("obu", "av1_nvenc"),
            _ => throw new NotSupportedException($"No NVENC mapping for {codecName}.")
        };

        try
        {
            _ = loader.Version;
            var codec = ffmpeg.avcodec_find_encoder_by_name(encoderName);
            if (codec == null) throw new NotSupportedException($"The FFmpeg bundle has no {encoderName} encoder.");

            _deviceRef = ffmpeg.av_hwdevice_ctx_alloc(AVHWDeviceType.AV_HWDEVICE_TYPE_D3D11VA);
            if (_deviceRef == null) throw new InvalidOperationException("FFmpeg could not allocate a D3D11VA device context.");
            var deviceContext = (AVHWDeviceContext*)_deviceRef->data;
            var d3d11Context = (AVD3D11VADeviceContext*)deviceContext->hwctx;
            converter.Device->AddRef();
            d3d11Context->device = (FFmpeg.AutoGen.ID3D11Device*)converter.Device;
            d3d11Context->BindFlags = (uint)BindFlag.RenderTarget;
            Check(ffmpeg.av_hwdevice_ctx_init(_deviceRef), "initialize D3D11VA device");

            _framesRef = ffmpeg.av_hwframe_ctx_alloc(_deviceRef);
            if (_framesRef == null) throw new InvalidOperationException("FFmpeg could not allocate a D3D11 frame context.");
            var framesContext = (AVHWFramesContext*)_framesRef->data;
            framesContext->format = AVPixelFormat.AV_PIX_FMT_D3D11;
            framesContext->sw_format = AVPixelFormat.AV_PIX_FMT_BGRA;
            framesContext->width = (width + 1) & ~1;
            framesContext->height = (height + 1) & ~1;
            framesContext->initial_pool_size = 0;
            var d3d11Frames = (AVD3D11VAFramesContext*)framesContext->hwctx;
            d3d11Frames->BindFlags = (uint)BindFlag.RenderTarget;
            Check(ffmpeg.av_hwframe_ctx_init(_framesRef), "initialize D3D11 frame pool");

            _encoder = ffmpeg.avcodec_alloc_context3(codec);
            if (_encoder == null) throw new InvalidOperationException("FFmpeg could not allocate an NVENC context.");
            _encoder->width = framesContext->width;
            _encoder->height = framesContext->height;
            _encoder->time_base = new AVRational { num = 1, den = fps };
            _encoder->framerate = new AVRational { num = fps, den = 1 };
            _encoder->pix_fmt = AVPixelFormat.AV_PIX_FMT_D3D11;
            _encoder->sw_pix_fmt = AVPixelFormat.AV_PIX_FMT_BGRA;
            _encoder->bit_rate = (long)bitrateMbps * 1_000_000;
            _encoder->gop_size = fps * 2;
            _encoder->max_b_frames = 0;
            _encoder->hw_frames_ctx = ffmpeg.av_buffer_ref(_framesRef);
            AVDictionary* options = null;
            try
            {
                ffmpeg.av_dict_set(&options, "preset", "p4", 0);
                ffmpeg.av_dict_set(&options, "tune", "ll", 0);
                Check(ffmpeg.avcodec_open2(_encoder, codec, &options), $"open {encoderName}");
            }
            finally
            {
                ffmpeg.av_dict_free(&options);
            }

            _frame = ffmpeg.av_frame_alloc();
            _packet = ffmpeg.av_packet_alloc();
            if (_frame == null || _packet == null)
                throw new InvalidOperationException("FFmpeg could not allocate a D3D11 frame or packet.");
            _frame->format = (int)AVPixelFormat.AV_PIX_FMT_D3D11;
            _frame->width = _encoder->width;
            _frame->height = _encoder->height;
            _frame->hw_frames_ctx = ffmpeg.av_buffer_ref(_framesRef);
            _output = new FileStream(rawPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read,
                1 << 20, FileOptions.SequentialScan);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void WriteFrame(D3D11ColorConverter converter)
    {
        if (_finished) throw new InvalidOperationException("The NVENC encoder is already finished.");
        Check(ffmpeg.av_hwframe_get_buffer(_framesRef, _frame, 0), "allocate D3D11 frame");
        var texture = (D3D11Texture2D*)_frame->data[0];
        converter.RenderTo((D3D11Resource*)texture, (uint)_encoder->width, (uint)_encoder->height);
        _frame->pts = _nextPts++;
        SubmitFrame(_frame);
        if (_lastFrame != null)
        {
            var previousFrame = _lastFrame;
            ffmpeg.av_frame_free(&previousFrame);
            _lastFrame = null;
        }
        _lastFrame = ffmpeg.av_frame_clone(_frame);
        if (_lastFrame == null) throw new InvalidOperationException("FFmpeg could not retain the final D3D11 frame.");
        ffmpeg.av_frame_unref(_frame);
    }

    public void WriteRepeatedFrame()
    {
        if (_finished) throw new InvalidOperationException("The NVENC encoder is already finished.");
        if (_lastFrame == null) return;
        _lastFrame->pts = _nextPts++;
        SubmitFrame(_lastFrame);
    }

    public void WriteFinalFrame()
    {
        if (_lastFrame == null) return;
        _lastFrame->pts = _nextPts++;
        SubmitFrame(_lastFrame);
    }

    public void Finish()
    {
        if (_finished) return;
        Check(ffmpeg.avcodec_send_frame(_encoder, null), "flush NVENC");
        DrainPackets(true);
        _output?.Flush(true);
        _output?.Dispose();
        _finished = true;
    }

    private void SubmitFrame(AVFrame* frame)
    {
        Check(ffmpeg.avcodec_send_frame(_encoder, frame), "send D3D11 frame to NVENC");
        DrainPackets(false);
    }

    private void DrainPackets(bool flushing)
    {
        while (true)
        {
            var result = ffmpeg.avcodec_receive_packet(_encoder, _packet);
            if (result == ffmpeg.AVERROR_EOF) return;
            if (result == ffmpeg.AVERROR(ffmpeg.EAGAIN))
            {
                if (flushing) return;
                return;
            }
            Check(result, "receive NVENC packet");
            try
            {
                _output!.Write(new ReadOnlySpan<byte>(_packet->data, _packet->size));
                if (_packet->size > 0) HasEncodedFrame = true;
            }
            finally
            {
                ffmpeg.av_packet_unref(_packet);
            }
        }
    }

    private static void Check(int result, string operation)
    {
        if (result >= 0) return;
        var error = stackalloc byte[1024];
        ffmpeg.av_strerror(result, error, 1024);
        throw new InvalidOperationException(
            $"FFmpeg {operation}: {Marshal.PtrToStringUTF8((IntPtr)error)} ({result.ToString(CultureInfo.InvariantCulture)}).");
    }

    public void Dispose()
    {
        _output?.Dispose();
        if (_packet != null)
        {
            var packet = _packet;
            ffmpeg.av_packet_free(&packet);
            _packet = null;
        }
        if (_lastFrame != null)
        {
            var lastFrame = _lastFrame;
            ffmpeg.av_frame_free(&lastFrame);
            _lastFrame = null;
        }
        if (_frame != null)
        {
            var frame = _frame;
            ffmpeg.av_frame_free(&frame);
            _frame = null;
        }
        if (_encoder != null)
        {
            var encoder = _encoder;
            ffmpeg.avcodec_free_context(&encoder);
            _encoder = null;
        }
        if (_framesRef != null)
        {
            var framesRef = _framesRef;
            ffmpeg.av_buffer_unref(&framesRef);
            _framesRef = null;
        }
        if (_deviceRef != null)
        {
            var deviceRef = _deviceRef;
            ffmpeg.av_buffer_unref(&deviceRef);
            _deviceRef = null;
        }
    }
}
