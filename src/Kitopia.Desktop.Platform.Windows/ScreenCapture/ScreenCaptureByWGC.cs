using System.Runtime.InteropServices;
using System.Threading.Channels;
using Windows.Graphics.Capture;
using OpenCvSharp;
using PluginCore;
using Silk.NET.Core.Contexts;
using Silk.NET.Core.Native;
using Silk.NET.Direct3D11;
using Silk.NET.DXGI;
using Vanara.PInvoke;
using WinRT;
using DirectXPixelFormat = Windows.Graphics.DirectX.DirectXPixelFormat;
using IDirect3DDevice = Windows.Graphics.DirectX.Direct3D11.IDirect3DDevice;
using IDirect3DSurface = Windows.Graphics.DirectX.Direct3D11.IDirect3DSurface;
using IInspectable = WinRT.IInspectable;
using Rect = PluginCore.Rect;

namespace Kitopia.Desktop.Platform.Windows.ScreenCapture;

internal readonly record struct ScreenCaptureFrameTimings(TimeSpan GpuColorTransformAndReadback, TimeSpan CpuFrameCopy, bool Hdr);

internal enum WgcScreenshotStage {
    CaptureFrame,
    OpenSourceTexture,
    InitializeConverter,
    CopySourceTexture,
    DispatchShader,
    ReadBack,
    Complete
}

public class ScreenCaptureByWgc : IScreenCapture {
    public List<WindowInfo> GetAllWindowInfo() {
        return ScreenCaptureInfoEx.GetAllWindowInfo().ToList();
    }

    public ScreenCaptureInfo GetScreenCaptureInfoByIndex(int index) {
        return default;
    }

    private static readonly Guid GraphicsCaptureItemGuid = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");

    [ComImport]
    [Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [ComVisible(true)]
    private interface IGraphicsCaptureItemInterop {
        IntPtr CreateForWindow(
            [In] IntPtr window,
            [In] ref Guid iid);

        IntPtr CreateForMonitor(
            [In] IntPtr monitor,
            [In] ref Guid iid);
    }

    [DllImport(
        "d3d11.dll",
        EntryPoint = "CreateDirect3D11DeviceFromDXGIDevice",
        SetLastError = true,
        CharSet = CharSet.Unicode,
        ExactSpelling = true,
        CallingConvention = CallingConvention.StdCall
    )]
    private static extern uint CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);

    private static unsafe ComPtr<ID3D11Resource> CreateSharpDxTexture2D(IDirect3DSurface surface) {
        var nativeObject = ((IWinRTObject)surface).NativeObject;
        var queryInterfaceReference = nativeObject.As(typeof(IDirect3DDxgiInterfaceAccess).GUID);
        using (queryInterfaceReference) {
            var queryInterface = queryInterfaceReference.AsInterface<IDirect3DDxgiInterfaceAccess>();
            try {
                var d3DPointer = (void*)queryInterface.GetInterface(ID3D11Resource.Guid);
                var comPtr = new ComPtr<ID3D11Resource>();
                comPtr.Handle = (ID3D11Resource*)d3DPointer;
                return comPtr;
            }
            finally {
                Marshal.ReleaseComObject(queryInterface);
            }
        }
    }


    [ComImport]
    [Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [ComVisible(true)]
    private interface IDirect3DDxgiInterfaceAccess {
        IntPtr GetInterface([In] ref Guid iid);
    }

    public Stack<ScreenCaptureResult> CaptureAllScreenMat() {
        var screenCaptureResults = new Stack<ScreenCaptureResult>();
        try {
            foreach (var screenCaptureInfo in GetAllScreenInfo()) {
                screenCaptureResults.Push(CaptureScreenMat(screenCaptureInfo));
            }

            return screenCaptureResults;
        }
        catch {
            foreach (var result in screenCaptureResults) result.Source?.Dispose();
            throw;
        }
    }


    public static (ComPtr<IDXGIAdapter1>, OutputDesc1) GetAdapterForMonitor(ComPtr<IDXGIFactory1> factory,
        IntPtr hMonitor) {
        ComPtr<IDXGIAdapter1> adapter = null;
        uint i = 0;
        while (factory.EnumAdapters1(i, ref adapter) == 0) {
            uint j = 0;
            ComPtr<IDXGIOutput> output = null;
            while (adapter.EnumOutputs(j, ref output) == 0) {
                OutputDesc desc = new OutputDesc();
                output.GetDesc(ref desc);
                if (desc.Monitor == hMonitor) {
                    using var ownedOutput = output;
                    try {
                        if (output.QueryInterface(out ComPtr<IDXGIOutput6> output6) != 0)
                            throw new InvalidOperationException("Failed to get IDXGIOutput6");
                        using (output6) {
                            var outputDesc = new OutputDesc1();
                            Marshal.ThrowExceptionForHR(output6.GetDesc1(ref outputDesc));
                            return (adapter, outputDesc);
                        }
                    }
                    catch {
                        adapter.Release();
                        throw;
                    }
                }

                output.Release();

                j++;
            }

            adapter.Release();
            i++;
        }

        throw new InvalidOperationException("No adapter found for the given monitor.");
    }

    public List<ScreenCaptureInfo> GetAllScreenInfo() {
        var screenCaptureInfos = new List<ScreenCaptureInfo>();
        User32.EnumDisplayMonitors(default, null, (arg1, _, arg3, _) => {
            if (arg3 == null || arg3.IsEmpty) {
                return true;
            }

            screenCaptureInfos.Add(new ScreenCaptureInfo {
                HMonitor = arg1.DangerousGetHandle(),
                SdrWhiteLevelScale = DisplayConfigHelper.GetSdrWhiteLevel(arg1.DangerousGetHandle()),
                ScreenInfo = new Rect(arg3.left, arg3.top, arg3.right - arg3.left, arg3.bottom - arg3.top),
                RequestRect = new Rect(0, 0, arg3.right - arg3.left, arg3.bottom - arg3.top)
            });
            return true;
        }, IntPtr.Zero);

        return screenCaptureInfos;
    }

    // A completed preview proves WGC support, not permission for another target. Windows still
    // authorizes each fresh capture item and session. Do not retain either across screenshots.
    private static volatile bool _previewSucceeded;

    internal static void CopyPreview(ScreenCaptureInfo screen, Span<byte> destination, int rowBytes) {
        if (screen.ScreenInfo is not { Width: > 0, Height: > 0 } || destination.IsEmpty)
            throw new ArgumentException("A display and destination are required for a screenshot preview.");

        // A failed preview (including activation or teardown) must leave the next probe enabled.
        try {
            CaptureFrames(screen, false, null, CancellationToken.None, preview: destination, previewStride: rowBytes);
            _previewSucceeded = true;
        }
        catch {
            _previewSucceeded = false;
            throw;
        }
    }

    public ScreenCaptureResult CaptureScreenMat(ScreenCaptureInfo screenCaptureInfo) =>
        CaptureFrames(screenCaptureInfo, false, null, CancellationToken.None);

    internal static unsafe ScreenCaptureResult CaptureFrames(ScreenCaptureInfo screenCaptureInfo, bool cursor,
        Action<Mat>? onFrame, CancellationToken stop, Action<ScreenCaptureFrameTimings>? frameTimings = null,
        Action<D3D11ColorConverter>? onGpuFrame = null, bool captureOnly = false, bool framePoolOnly = false,
        bool debugDevice = false, WgcScreenshotStage stage = WgcScreenshotStage.Complete,
        TimeSpan sampleInterval = default, CancellationToken finish = default,
        Span<byte> preview = default, int previewStride = 0) {
        if (captureOnly) stage = WgcScreenshotStage.CaptureFrame;
        stop.ThrowIfCancellationRequested();
        if ((preview.IsEmpty || !_previewSucceeded) && !GraphicsCaptureSession.IsSupported())
            throw new PlatformNotSupportedException("Windows Graphics Capture is unavailable.");

        switch (screenCaptureInfo.ScreenCaptureType) {
            case ScreenCaptureType.屏幕: {
                screenCaptureInfo.ThrowIfCantGetValidScreenIntptr();
                break;
            }
            case ScreenCaptureType.窗口: {
                screenCaptureInfo.ThrowIfCantGetValidWindowHandle(useSelectedHandle: onFrame != null || onGpuFrame != null);
                break;
            }
        }

        using var factory2 = ActivationFactory.Get(typeof(GraphicsCaptureItem).FullName);
        using var interopReference = factory2.As(typeof(IGraphicsCaptureItemInterop).GUID);
        var interop = interopReference.AsInterface<IGraphicsCaptureItemInterop>();
        IntPtr itemPointer = IntPtr.Zero;
        try {
            switch (screenCaptureInfo.ScreenCaptureType) {
                case ScreenCaptureType.屏幕: {
                    itemPointer = interop.CreateForMonitor(screenCaptureInfo.HMonitor, GraphicsCaptureItemGuid);
                    break;
                }
                case ScreenCaptureType.窗口: {
                    itemPointer =
                        interop.CreateForWindow(screenCaptureInfo.WindowInfo!.Value.Hwnd, GraphicsCaptureItemGuid);
                    break;
                }
            }
        }
        finally {
            Marshal.ReleaseComObject(interop);
        }

        GraphicsCaptureItem item;
        try {
            item = MarshalInterface<GraphicsCaptureItem>.FromAbi(itemPointer);
        }
        finally {
            if (itemPointer != IntPtr.Zero) Marshal.Release(itemPointer);
        }
        ComPtr<IDXGIAdapter1> adapter1 = default;
        ComPtr<ID3D11DeviceContext> context = default;
        ComPtr<ID3D11Device> d3DDevice = default;
        try {
            using var dxgi = new DXGI(new DefaultNativeContext("dxgi"));
            using var d3D11 = new D3D11(new DefaultNativeContext("d3d11"));
            using var factory = dxgi.CreateDXGIFactory1<IDXGIFactory1>();
            var adapterForMonitor = GetAdapterForMonitor(factory, screenCaptureInfo.HMonitor);
            adapter1 = adapterForMonitor.Item1;

            var featureLevel = D3DFeatureLevel.Level110;
            var deviceFlags = CreateDeviceFlag.BgraSupport;
            if (debugDevice) deviceFlags |= CreateDeviceFlag.Debug;
            Marshal.ThrowExceptionForHR(d3D11.CreateDevice((IDXGIAdapter*)adapter1.Handle, D3DDriverType.Unknown,
                IntPtr.Zero, (uint)deviceFlags, &featureLevel, 1, D3D11.SdkVersion,
                d3DDevice.GetAddressOf(), null, context.GetAddressOf()));

            using var dxgiDevice = d3DDevice.Handle->QueryInterface<IDXGIDevice3>();
            Marshal.ThrowExceptionForHR((int)CreateDirect3D11DeviceFromDXGIDevice((IntPtr)dxgiDevice.Handle,
                out var devicePointer));
            IDirect3DDevice device;
            try {
                device = MarshalInterface<IDirect3DDevice>.FromAbi(devicePointer);
            }
            finally {
                Marshal.Release(devicePointer);
            }

            using var graphicsDevice = device;
            var hdr = adapterForMonitor.Item2.ColorSpace.ToString().EndsWith("2020");
            var size = item.Size;
            if (size.Width <= 0 || size.Height <= 0)
                throw new InvalidOperationException("The capture target is empty.");
            var (startX, startY, captureWidth, captureHeight) = GetCaptureRegion(screenCaptureInfo, size.Width,
                size.Height);
            if (!preview.IsEmpty && (screenCaptureInfo.ScreenInfo is not { } bounds ||
                bounds.Width != captureWidth || bounds.Height != captureHeight))
                throw new InvalidOperationException("The display changed size during capture.");
            var hdrToSdrMatrix = hdr && stage >= WgcScreenshotStage.InitializeConverter
                ? GetHdrToSdrMatrix(adapterForMonitor.Item2)
                : null;
            var sourceFormat = hdr ? Format.FormatR16G16B16A16Float : Format.FormatR8G8B8A8Unorm;
            var singleFrame = onFrame == null && onGpuFrame == null;
            var screenshot = singleFrame && stage == WgcScreenshotStage.Complete;
            var directBgra = screenshot && !hdr;
            var frameBufferCount = singleFrame ? 1 : 2;
            var pixelFormat = hdr ? DirectXPixelFormat.R16G16B16A16Float : directBgra
                ? DirectXPixelFormat.B8G8R8A8UIntNormalized : DirectXPixelFormat.R8G8B8A8UIntNormalized;
            using var framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(graphicsDevice,
                pixelFormat, frameBufferCount, size);
            if (framePoolOnly)
                return new ScreenCaptureResult { Info = screenCaptureInfo, Source = new Mat() };
            // The WinRT callbacks only signal; the caller owns all D3D context access.
            var frames = Channel.CreateBounded<bool>(1);
            void FrameArrived(Direct3D11CaptureFramePool _, object args) => frames.Writer.TryWrite(true);
            void ItemClosed(GraphicsCaptureItem _, object args) => frames.Writer.TryComplete(
                new InvalidOperationException("The capture target was closed or disconnected."));
            D3D11ColorConverter? colorConverter = null;
            var session = framePool.CreateCaptureSession(item);
            try {
                session.IsCursorCaptureEnabled = cursor;
                item.Closed += ItemClosed;
                framePool.FrameArrived += FrameArrived;
                if (!screenshot && stage >= WgcScreenshotStage.InitializeConverter)
                    colorConverter = new D3D11ColorConverter(d3DDevice, context,
                        (uint)size.Width, (uint)size.Height, sourceFormat, hdr, hdrToSdrMatrix,
                        screenCaptureInfo.SdrWhiteLevelScale, startX, startY, captureWidth, captureHeight);
                session.StartCapture();
                var startTime = System.Diagnostics.Stopwatch.StartNew();
                TimeSpan? finishObservedAt = null;
                var drainedFrames = 0;
                var receivedFrame = false;
                while (true) {
                    var ready = frames.Reader.WaitToReadAsync(stop).AsTask();
                    while (Task.WaitAny([ready], finish.CanBeCanceled ? 300 : 1000, stop) != 0) {
                        // A static desktop may stop sending frames. Give a pending frame time to arrive after Finish.
                        if (finish.IsCancellationRequested) {
                            finishObservedAt ??= startTime.Elapsed;
                            if (startTime.Elapsed - finishObservedAt >= TimeSpan.FromMilliseconds(300) && !ready.IsCompleted)
                                return new ScreenCaptureResult { Info = screenCaptureInfo };
                        }
                        Marshal.ThrowExceptionForHR(d3DDevice.GetDeviceRemovedReason());
                        if (!receivedFrame && startTime.Elapsed >= TimeSpan.FromSeconds(10))
                            throw new TimeoutException("The capture target did not produce a frame.");
                    }
                    if (!ready.GetAwaiter().GetResult())
                        throw new InvalidOperationException("The capture session ended unexpectedly.");
                    frames.Reader.TryRead(out _);
                    while (true) {
                        stop.ThrowIfCancellationRequested();
                        var frame = framePool.TryGetNextFrame();
                        if (frame == null) break;
                        var draining = false;
                        if (finish.IsCancellationRequested) {
                            // Start the settle window after any in-flight callback. Then process queued frames before returning.
                            finishObservedAt ??= startTime.Elapsed;
                            draining = startTime.Elapsed - finishObservedAt >= TimeSpan.FromMilliseconds(300);
                        }
                        var recreateFramePool = false;
                        try {
                            var content = frame.ContentSize;
                            if (content.Width != size.Width || content.Height != size.Height)
                            {
                                if (singleFrame ||
                                    screenCaptureInfo.ScreenCaptureType != ScreenCaptureType.窗口 ||
                                    content.Width <= 0 || content.Height <= 0)
                                    throw new InvalidOperationException("The capture target changed size during capture.");
                                size = content;
                                recreateFramePool = true;
                            }
                            else if (stage >= WgcScreenshotStage.OpenSourceTexture) {
                                // The surface owns a texture reference independently of the frame and the DXGI resource.
                                using var surface = frame.Surface;
                                using var sourceResource = CreateSharpDxTexture2D(surface);
                                if (directBgra) {
                                    var pixels = D3D11ColorConverter.ReadBgraRegion(d3DDevice, context, sourceResource,
                                        startX, startY, captureWidth, captureHeight, preview, previewStride);
                                    return new ScreenCaptureResult { Info = screenCaptureInfo, Source = pixels };
                                }
                                if (screenshot) {
                                    using var converter = new D3D11ColorConverter(d3DDevice, context,
                                        (uint)size.Width, (uint)size.Height, sourceFormat, hdr, hdrToSdrMatrix,
                                        screenCaptureInfo.SdrWhiteLevelScale, startX, startY, captureWidth, captureHeight,
                                        singleFrame: sourceResource);
                                    var pixels = converter.Convert(true, preview, previewStride);
                                    return new ScreenCaptureResult { Info = screenCaptureInfo, Source = pixels };
                                }
                                if (stage >= WgcScreenshotStage.CopySourceTexture)
                                    colorConverter!.CopySource(sourceResource);
                            }
                        }
                        finally {
                            frame.Dispose();
                            ((IWinRTObject)frame).NativeObject.Dispose();
                        }

                        if (recreateFramePool)
                        {
                            framePool.Recreate(graphicsDevice, pixelFormat, frameBufferCount, size);
                            colorConverter?.Dispose();
                            colorConverter = null;
                            colorConverter = new D3D11ColorConverter(d3DDevice, context,
                                (uint)size.Width, (uint)size.Height, sourceFormat, hdr, hdrToSdrMatrix,
                                screenCaptureInfo.SdrWhiteLevelScale, 0, 0, size.Width, size.Height,
                                captureWidth, captureHeight);
                            continue;
                        }
                        if (stage != WgcScreenshotStage.Complete) {
                            if (stage == WgcScreenshotStage.ReadBack) colorConverter!.Convert(copyPixels: false);
                            else if (stage == WgcScreenshotStage.DispatchShader) colorConverter!.DispatchShader();
                            return new ScreenCaptureResult { Info = screenCaptureInfo };
                        }
                        if (onGpuFrame is not null) {
                            onGpuFrame(colorConverter!);
                            receivedFrame = true;
                            continue;
                        }

                        System.Diagnostics.Debug.Assert(onFrame is not null);
                        var mat = colorConverter!.Convert();
                        var readbackElapsed = frameTimings is null
                            ? TimeSpan.Zero
                            : colorConverter.LastGpuTime;
                        var conversionElapsed = frameTimings is null
                            ? TimeSpan.Zero
                            : colorConverter.LastReadbackTime;

                        using (mat) {
                            if (mat.Empty())
                                throw new InvalidOperationException("The recording region is empty.");
                            onFrame(mat);
                        }
                        if (draining && ++drainedFrames == frameBufferCount)
                            return new ScreenCaptureResult { Info = screenCaptureInfo };
                        frameTimings?.Invoke(new ScreenCaptureFrameTimings(readbackElapsed, conversionElapsed, hdr));
                        receivedFrame = true;
                        if (sampleInterval > TimeSpan.Zero && !finish.IsCancellationRequested &&
                            stop.WaitHandle.WaitOne(sampleInterval)) stop.ThrowIfCancellationRequested();
                    }
                }
            }
            finally {
                try {
                    framePool.FrameArrived -= FrameArrived;
                    item.Closed -= ItemClosed;
                }
                finally {
                    colorConverter?.Dispose();
                    try {
                        session.Dispose();
                    }
                    finally {
                        while (framePool.TryGetNextFrame() is { } pendingFrame) {
                            pendingFrame.Dispose();
                            ((IWinRTObject)pendingFrame).NativeObject.Dispose();
                        }
                    }
                }
            }
        }
        finally {
            if (context.Handle != null) {
                context.Handle->ClearState();
                context.Handle->Flush();
                context.Release();
            }
            try {
                if ((captureOnly || debugDevice) && d3DDevice.Handle != null) {
                    d3DDevice.Handle->AddRef();
                    var deviceReferenceCount = d3DDevice.Handle->Release();
                    Console.WriteLine($"WGC_DIAGNOSTIC_DEVICE_REFERENCE_COUNT={deviceReferenceCount}");
                    if (debugDevice) ReportLiveObjects(d3DDevice);
                }
            }
            finally {
                d3DDevice.Release();
                adapter1.Release();
                // CsWinRT owns the cached GraphicsCaptureItem projection. Its native reference can be reused by another capture.
                GC.KeepAlive(item);
            }
        }
    }

    private static unsafe void ReportLiveObjects(ComPtr<ID3D11Device> device) {
        Marshal.ThrowExceptionForHR(device.QueryInterface(out ComPtr<ID3D11Debug> debug));
        using (debug) {
            Marshal.ThrowExceptionForHR(device.QueryInterface(out ComPtr<ID3D11InfoQueue> infoQueue));
            using (infoQueue) {
                var firstMessage = infoQueue.Handle->GetNumStoredMessages();
                Marshal.ThrowExceptionForHR(debug.Handle->ReportLiveDeviceObjects(RldoFlags.Detail));
                var messageCount = infoQueue.Handle->GetNumStoredMessages();
                for (var index = firstMessage; index < messageCount; index++) {
                    nuint size = 0;
                    Marshal.ThrowExceptionForHR(infoQueue.Handle->GetMessageA(index, (Message*)null, &size));
                    var buffer = new byte[checked((int)size)];
                    fixed (byte* pointer = buffer) {
                        var message = (Message*)pointer;
                        Marshal.ThrowExceptionForHR(infoQueue.Handle->GetMessageA(index, message, &size));
                        Console.WriteLine($"WGC_LIVE_OBJECT {Marshal.PtrToStringAnsi((nint)message->PDescription)}");
                    }
                }
            }
        }
    }

    private static (int StartX, int StartY, int Width, int Height) GetCaptureRegion(ScreenCaptureInfo info,
        int sourceWidth, int sourceHeight) {
        if (info.ScreenCaptureType == ScreenCaptureType.窗口 ||
            info is not { RequestRect: not null, ScreenInfo: not null })
            return (0, 0, sourceWidth, sourceHeight);

        var boundsWidth = Math.Min(sourceWidth, info.ScreenInfo.Value.Width);
        var boundsHeight = Math.Min(sourceHeight, info.ScreenInfo.Value.Height);
        if (boundsWidth <= 0 || boundsHeight <= 0)
            throw new InvalidOperationException("The capture target has no drawable area.");

        var startX = Math.Clamp(info.RequestRect.Value.X, 0, boundsWidth - 1);
        var startY = Math.Clamp(info.RequestRect.Value.Y, 0, boundsHeight - 1);
        var endX = Math.Clamp(info.RequestRect.Value.X + info.RequestRect.Value.Width, 0, boundsWidth);
        var endY = Math.Clamp(info.RequestRect.Value.Y + info.RequestRect.Value.Height, 0, boundsHeight);
        return (startX, startY, endX - startX, endY - startY);
    }

    private static unsafe float[,] GetHdrToSdrMatrix(OutputDesc1 outputDesc) => ColorSpaceCtr.CtrColorSpace([
            outputDesc.RedPrimary[0], outputDesc.RedPrimary[1],
            outputDesc.GreenPrimary[0], outputDesc.GreenPrimary[1],
            outputDesc.BluePrimary[0], outputDesc.BluePrimary[1],
            outputDesc.WhitePoint[0], outputDesc.WhitePoint[1]
        ], [
            .640f, .330f, .300f, .600f, .150f, .060f, .3127f, .3290f
        ]);
}
