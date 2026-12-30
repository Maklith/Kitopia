using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Platform;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Platform;
using Avalonia.Platform.Surfaces;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;

namespace Kitopia.Desktop.Platform.Windows.ScreenCapture;

/// <summary>Use the Win32 window's own framebuffer for the full-desktop selector only.</summary>
public static class CaptureWindowPlatform
{
    [ThreadStatic] private static bool _creatingSelector;

    public static void Configure(AppBuilder builder)
    {
        builder.AfterPlatformServicesSetup(_ =>
        {
            if (AvaloniaLocator.Current.GetService<IPlatformGraphics>() is not { } graphics) return;

            // Win32 decides whether to request WS_EX_NOREDIRECTIONBITMAP before creating the HWND.
            // Changing the style afterwards cannot give the window a GDI redirection surface.
            // Register once at startup; never replace services while another thread is rendering.
            AvaloniaLocator.CurrentMutable.Bind<IPlatformGraphics?>().ToFunc<IPlatformGraphics?>(() =>
            {
                if (!_creatingSelector) return graphics;
                // Consume the request before CreateWindowEx can dispatch reentrant window messages.
                _creatingSelector = false;
                return null;
            });
        });
    }

    public static IWindowImpl CreateWindow()
    {
        Dispatcher.UIThread.VerifyAccess();
        _creatingSelector = true;
        try
        {
            var window = PlatformManager.CreateWindow();
            // Headless, software-only and non-configured hosts use their original implementation.
            if (_creatingSelector || window is not IWin32OptionsTopLevelImpl options) return window;
            return new FramebufferWindow(window, options);
        }
        finally
        {
            _creatingSelector = false;
        }
    }

    // Win32 always exposes the global GPU compositor, even for an HWND with only a framebuffer.
    // Share the raster scheduler, not the full-screen surfaces. WindowImpl owns and disposes those.
    private sealed class FramebufferWindow(IWindowImpl window, IWin32OptionsTopLevelImpl options)
        : IWindowImpl, IWin32OptionsTopLevelImpl
    {
        private static readonly Compositor Raster = new(null);
        public Compositor Compositor => Raster;
        public IPlatformRenderSurface[] Surfaces => window.Surfaces;
        public void Dispose() => window.Dispose();

        public double DesktopScaling => window.DesktopScaling;
        public IPlatformHandle? Handle => window.Handle;
        public Size ClientSize => window.ClientSize;
        public double RenderScaling => window.RenderScaling;
        public Action<RawInputEventArgs>? Input { get => window.Input; set => window.Input = value; }
        public Action<ITopLevelImpl.PaintOptions?>? Paint { get => window.Paint; set => window.Paint = value; }
        public Action<Size, WindowResizeReason>? Resized { get => window.Resized; set => window.Resized = value; }
        public Action<double>? ScalingChanged { get => window.ScalingChanged; set => window.ScalingChanged = value; }
        public Action<WindowTransparencyLevel>? TransparencyLevelChanged
        {
            get => window.TransparencyLevelChanged;
            set => window.TransparencyLevelChanged = value;
        }
        public object? PlatformSpecificSceneInfo => window.PlatformSpecificSceneInfo;
        public Action<object?>? PlatformSpecificSceneInfoChanged
        {
            get => window.PlatformSpecificSceneInfoChanged;
            set => window.PlatformSpecificSceneInfoChanged = value;
        }
        public void SetInputRoot(IInputRoot inputRoot) => window.SetInputRoot(inputRoot);
        public Point PointToClient(PixelPoint point) => window.PointToClient(point);
        public PixelPoint PointToScreen(Point point) => window.PointToScreen(point);
        public void SetCursor(ICursorImpl? cursor) => window.SetCursor(cursor);
        public Action? Closed { get => window.Closed; set => window.Closed = value; }
        public Action? LostFocus { get => window.LostFocus; set => window.LostFocus = value; }
        public IPopupImpl? CreatePopup() => window.CreatePopup();
        public void SetTransparencyLevelHint(IReadOnlyList<WindowTransparencyLevel> levels) => window.SetTransparencyLevelHint(levels);
        public WindowTransparencyLevel TransparencyLevel => window.TransparencyLevel;
        public AcrylicPlatformCompensationLevels AcrylicCompensationLevels => window.AcrylicCompensationLevels;
        public void SetFrameThemeVariant(PlatformThemeVariant? theme) => window.SetFrameThemeVariant(theme);
        public Size? FrameSize => window.FrameSize;
        public void Show(bool activate, bool isDialog) => window.Show(activate, isDialog);
        public void Hide() => window.Hide();
        public PixelPoint Position => window.Position;
        public Action<PixelPoint>? PositionChanged { get => window.PositionChanged; set => window.PositionChanged = value; }
        public void Activate() => window.Activate();
        public Action? Deactivated { get => window.Deactivated; set => window.Deactivated = value; }
        public Action? Activated { get => window.Activated; set => window.Activated = value; }
        public Size MaxAutoSizeHint => window.MaxAutoSizeHint;
        public void SetTopmost(bool value) => window.SetTopmost(value);
        public WindowState WindowState { get => window.WindowState; set => window.WindowState = value; }
        public bool WindowStateGetterIsUsable => window.WindowStateGetterIsUsable;
        public Action<WindowState>? WindowStateChanged { get => window.WindowStateChanged; set => window.WindowStateChanged = value; }
        public void SetTitle(string? title) => window.SetTitle(title);
        public void SetParent(IWindowImpl? parent) => window.SetParent(parent);
        public void SetEnabled(bool enable) => window.SetEnabled(enable);
        public Action? GotInputWhenDisabled { get => window.GotInputWhenDisabled; set => window.GotInputWhenDisabled = value; }
        public void SetWindowDecorations(WindowDecorations enabled) => window.SetWindowDecorations(enabled);
        public void SetIcon(IWindowIconImpl? icon) => window.SetIcon(icon);
        public void ShowTaskbarIcon(bool value) => window.ShowTaskbarIcon(value);
        public void CanResize(bool value) => window.CanResize(value);
        public void SetCanMinimize(bool value) => window.SetCanMinimize(value);
        public void SetCanMaximize(bool value) => window.SetCanMaximize(value);
        public Func<WindowCloseReason, bool>? Closing { get => window.Closing; set => window.Closing = value; }
        public bool IsClientAreaExtendedToDecorations => window.IsClientAreaExtendedToDecorations;
        public Action<bool>? ExtendClientAreaToDecorationsChanged
        {
            get => window.ExtendClientAreaToDecorationsChanged;
            set => window.ExtendClientAreaToDecorationsChanged = value;
        }
        public bool NeedsManagedDecorations => window.NeedsManagedDecorations;
        public PlatformRequestedDrawnDecoration RequestedDrawnDecorations => window.RequestedDrawnDecorations;
        public Thickness ExtendedMargins => window.ExtendedMargins;
        public Thickness OffScreenMargin => window.OffScreenMargin;
        public void BeginMoveDrag(PointerPressedEventArgs e) => window.BeginMoveDrag(e);
        public void BeginResizeDrag(WindowEdge edge, PointerPressedEventArgs e) => window.BeginResizeDrag(edge, e);
        public void Resize(Size clientSize, WindowResizeReason reason) => window.Resize(clientSize, reason);
        public void Move(PixelPoint point) => window.Move(point);
        public void SetMinMaxSize(Size minSize, Size maxSize) => window.SetMinMaxSize(minSize, maxSize);
        public void SetExtendClientAreaToDecorationsHint(bool hint) => window.SetExtendClientAreaToDecorationsHint(hint);
        public void SetExtendClientAreaTitleBarHeightHint(double height) => window.SetExtendClientAreaTitleBarHeightHint(height);
        public object? TryGetFeature(Type type) => window.TryGetFeature(type);
        public Win32Properties.CustomWindowStylesCallback? WindowStylesCallback
        {
            get => options.WindowStylesCallback;
            set => options.WindowStylesCallback = value;
        }
        public Win32Properties.CustomWndProcHookCallback? WndProcHookCallback
        {
            get => options.WndProcHookCallback;
            set => options.WndProcHookCallback = value;
        }
        public void SetWindowCornerPreference(Win32Properties.WindowCornerPreference preference) => options.SetWindowCornerPreference(preference);
    }
}
