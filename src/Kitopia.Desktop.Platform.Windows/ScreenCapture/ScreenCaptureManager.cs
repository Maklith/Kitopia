using System.Reactive.Disposables;
using System.Runtime.InteropServices;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using OpenCvSharp;
using PluginCore;
using SharpHook;
using SharpHook.Data;
using Vanara.PInvoke;
using Rect = PluginCore.Rect;

namespace Kitopia.Desktop.Platform.Windows.ScreenCapture;

public class ScreenCaptureManager(IServiceProvider services) : IScreenCaptureManager, IScrollingScreenCapture, IScreenCapturePreview
{
    internal const User32.WindowDisplayAffinity ExcludeFromCapture = (User32.WindowDisplayAffinity)0x11;

    public bool TryExcludeWindowFromCapture(nint windowHandle) =>
        User32.SetWindowDisplayAffinity(windowHandle, ExcludeFromCapture);

    public (IDisposable Subscription, Func<bool>? ScrollDown)? WatchInput(Rect selection, int anchorX, int anchorY,
        Action takeOver, Action cancel)
    {
        var hook = services.GetService<SimpleGlobalHook>();
        if (hook is not { IsRunning: true }) return null;

        var anchorWindow = User32.WindowFromPoint(new POINT(anchorX, anchorY));
        var sourceWindow = User32.GetAncestor(anchorWindow, User32.GetAncestorFlag.GA_ROOT);
        if (!sourceWindow.IsNull && User32.GetForegroundWindow() != sourceWindow)
            User32.SetForegroundWindow(sourceWindow);

        bool IsOverSource(int x, int y) => !sourceWindow.IsNull &&
            User32.GetAncestor(User32.WindowFromPoint(new POINT(x, y)), User32.GetAncestorFlag.GA_ROOT) == sourceWindow;

        static User32.MouseWheelRouting GetWheelRouting() =>
            User32.SystemParametersInfo(User32.SPI.SPI_GETMOUSEWHEELROUTING, out User32.MouseWheelRouting routing)
                ? routing
                : User32.MouseWheelRouting.MOUSEWHEEL_ROUTING_FOCUS;

        void OnWheel(object? sender, MouseWheelHookEventArgs e)
        {
            if (e.IsEventSimulated || sourceWindow.IsNull) return;
            var sourceIsForeground = User32.GetForegroundWindow() == sourceWindow;
            var targetsSource = GetWheelRouting() switch
            {
                User32.MouseWheelRouting.MOUSEWHEEL_ROUTING_MOUSE_POS => IsOverSource(e.Data.X, e.Data.Y),
                // Hybrid can route to either the focused desktop app or the Store app under the pointer.
                User32.MouseWheelRouting.MOUSEWHEEL_ROUTING_HYBRID => sourceIsForeground || IsOverSource(e.Data.X, e.Data.Y),
                _ => sourceIsForeground
            };
            if (targetsSource) takeOver();
        }

        void OnDrag(object? sender, MouseHookEventArgs e)
        {
            if (!e.IsEventSimulated && (e.RawEvent.Mask & EventMask.Button1) != 0 && IsOverSource(e.Data.X, e.Data.Y))
                takeOver();
        }

        void OnKey(object? sender, KeyboardHookEventArgs e)
        {
            if (e.Data.KeyCode == KeyCode.VcEscape)
            {
                e.SuppressEvent = true;
                cancel();
            }
            else if (!e.IsEventSimulated && e.Data.KeyCode is (KeyCode.VcUp or KeyCode.VcDown or KeyCode.VcPageUp
                     or KeyCode.VcPageDown or KeyCode.VcHome or KeyCode.VcEnd or KeyCode.VcSpace) &&
                     !sourceWindow.IsNull && User32.GetForegroundWindow() == sourceWindow)
            {
                takeOver();
            }
        }

        var simulator = services.GetRequiredService<IEventSimulator>();
        var rotation = (short)-Math.Clamp(120 * selection.Height / 600, 120, 360);
        // Windows can send the wheel to the focused control instead of the control under the pointer.
        bool RoutesWheelToAnchor()
        {
            if (GetWheelRouting() == User32.MouseWheelRouting.MOUSEWHEEL_ROUTING_MOUSE_POS) return true;

            var foreground = new User32.GUITHREADINFO { cbSize = (uint)Marshal.SizeOf<User32.GUITHREADINFO>() };
            return User32.GetGUIThreadInfo(0, ref foreground) && foreground.hwndFocus == anchorWindow;
        }

        bool ScrollDown() => User32.GetForegroundWindow() == sourceWindow &&
                             User32.GetCursorPos(out var cursor) && cursor.X == anchorX && cursor.Y == anchorY &&
                             User32.WindowFromPoint(cursor) == anchorWindow && RoutesWheelToAnchor() &&
                             simulator.SimulateMouseWheel(rotation) == UioHookResult.Success;

        hook.MouseWheel += OnWheel;
        hook.MouseDragged += OnDrag;
        hook.KeyPressed += OnKey;
        return (Disposable.Create(() =>
        {
            hook.KeyPressed -= OnKey;
            hook.MouseDragged -= OnDrag;
            hook.MouseWheel -= OnWheel;
        }), sourceWindow.IsNull ? null : ScrollDown);
    }

    public Task CaptureAsync(ScreenCaptureInfo info, Action<Mat> onFrame, CancellationToken finish,
        CancellationToken cancellationToken) => Task.Run(() => ScreenCaptureByWgc.CaptureFrames(info, false, onFrame,
        cancellationToken, sampleInterval: TimeSpan.FromMilliseconds(100), finish: finish), cancellationToken);

    public void SetCaptureMethodName(string methodName)
    {
        ConfigManger.Config.截图方法 = methodName;
    }

    public List<string> GetCaptureMethodName()
    {
        return ["自动", "WGC"];
    }

    public List<ScreenCaptureInfo> GetAllScreenInfo()
    {
        var screenCaptures = services.GetServices<IScreenCapture>();
        switch (ConfigManger.Config.截图方法)
        {

            case "WGC":
            {
                var firstOrDefault = screenCaptures.FirstOrDefault(e => e.GetType() == typeof(ScreenCaptureByWgc));
                if (firstOrDefault is null)
                {
                    ConfigManger.Config.截图方法 = "自动";
                    return new List<ScreenCaptureInfo>();
                }

                return firstOrDefault.GetAllScreenInfo();
            }
            default:
            {
                foreach (var screenCapture in screenCaptures)
                {
                    var screenCaptureInfos = screenCapture.GetAllScreenInfo();
                    if (screenCaptureInfos.Count > 0) return screenCaptureInfos;
                }

                break;
            }
        }

        return [];
    }
    public List<WindowInfo> GetAllWindowInfo()
    {
        var screenCaptures = services.GetServices<IScreenCapture>();
        switch (ConfigManger.Config.截图方法)
        {

            case "WGC":
            {
                var firstOrDefault = screenCaptures.FirstOrDefault(e => e.GetType() == typeof(ScreenCaptureByWgc));
                if (firstOrDefault is null)
                {
                    ConfigManger.Config.截图方法 = "自动";
                    return new List<WindowInfo>();
                }

                return firstOrDefault.GetAllWindowInfo();
            }
            default:
            {
                foreach (var screenCapture in screenCaptures)
                {
                    var screenCaptureInfos = screenCapture.GetAllWindowInfo();
                    if (screenCaptureInfos.Count > 0) return screenCaptureInfos;
                }

                break;
            }
        }

        return [];
    }

    public ScreenCaptureInfo GetScreenCaptureInfoByIndex(int index)
    {
        return default;
    }

   

    public List<ScreenCaptureInfo>? GetPreviewScreens()
    {
        // Leave provider selection and fallback to CaptureAllScreenBytes for custom capture configurations.
        if (services.GetServices<IScreenCapture>() is not IReadOnlyList<IScreenCapture> { Count: 1 } captures ||
            captures[0].GetType() != typeof(ScreenCaptureByWgc)) return null;
        var screens = captures[0].GetAllScreenInfo();
        screens.Reverse(); // Same overlap order as the stack returned by CaptureAllScreenMat.
        return screens.Count == 0 ? null : screens;
    }

    public void CopyPreview(ScreenCaptureInfo screen, Span<byte> destination, int rowBytes) =>
        ScreenCaptureByWgc.CopyPreview(screen, destination, rowBytes);

    public Stack<ScreenCaptureResult> CaptureAllScreenBytes()
    {
        var screenCaptures = services.GetServices<IScreenCapture>();
        switch (ConfigManger.Config.截图方法)
        {
            

            case "WGC":
            {
                var firstOrDefault = screenCaptures.FirstOrDefault(e => e.GetType() == typeof(ScreenCaptureByWgc));
                if (firstOrDefault is null)
                {
                    ConfigManger.Config.截图方法 = "自动";
                    return new Stack<ScreenCaptureResult>();
                }

                return firstOrDefault.CaptureAllScreenMat();
            }
            default:
            {
                foreach (var screenCapture in screenCaptures)
                {
                    var screenCaptureInfos = screenCapture.CaptureAllScreenMat();
                    if (screenCaptureInfos.Count > 0) return screenCaptureInfos;
                }

                break;
            }
        }

        return [];
    }
    

    public ScreenCaptureResult CaptureScreenBytes(ScreenCaptureInfo screenCaptureInfo)
    {
        var screenCaptures = services.GetServices<IScreenCapture>();
        switch (ConfigManger.Config.截图方法)
        {
          

            case "WGC":
            {
                var firstOrDefault = screenCaptures.FirstOrDefault(e => e.GetType() == typeof(ScreenCaptureByWgc));
                if (firstOrDefault is null)
                {
                    ConfigManger.Config.截图方法 = "自动";
                    return new ScreenCaptureResult();
                }

                return firstOrDefault.CaptureScreenMat(screenCaptureInfo);
            }
            default:
            {
                foreach (var screenCapture in screenCaptures)
                {
                    var screenCaptureInfos = screenCapture.CaptureScreenMat(screenCaptureInfo);
                    return screenCaptureInfos;
                }

                break;
            }
        }
        return default;
    }
}