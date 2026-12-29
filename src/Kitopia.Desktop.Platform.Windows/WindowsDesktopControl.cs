using System.ComponentModel;
using System.Drawing;
using System.Runtime.InteropServices;
using Avalonia.Threading;
using NAudio.CoreAudioApi;
using PluginCore;
using Vanara.PInvoke;
using static Vanara.PInvoke.Shell32;

namespace Kitopia.Desktop.Platform.Windows;

public sealed class WindowsDesktopControl(IScreenCapture capture) : IDesktopControl
{
    public Point GetMousePosition()
    {
        Check(User32.GetCursorPos(out var point));
        return new Point(point.X, point.Y);
    }

    public IReadOnlyList<ScreenCaptureInfo> GetScreens() => capture.GetAllScreenInfo();

    public nint GetForegroundWindow() => (nint)User32.GetForegroundWindow();

    public bool WindowExists(nint handle) =>
        handle != 0 && handle != (nint)HWND.HWND_BROADCAST && User32.IsWindow(handle);

    private HWND RequireWindow(nint handle) => WindowExists(handle)
        ? (HWND)handle : throw new Win32Exception((int)Win32Error.ERROR_INVALID_WINDOW_HANDLE);

    public Rect GetWindowBounds(nint handle)
    {
        Check(User32.GetWindowRect(RequireWindow(handle), out var bounds));
        return new Rect(bounds.left, bounds.top, bounds.Width, bounds.Height);
    }

    private const User32.SetWindowPosFlags PositionFlags = User32.SetWindowPosFlags.SWP_NOACTIVATE |
        User32.SetWindowPosFlags.SWP_NOZORDER;

    public void MoveWindow(nint handle, int x, int y) =>
        Check(User32.SetWindowPos(RequireWindow(handle), default, x, y, 0, 0,
            PositionFlags | User32.SetWindowPosFlags.SWP_NOSIZE));

    public void ResizeWindow(nint handle, int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        Check(User32.SetWindowPos(RequireWindow(handle), default, 0, 0, width, height,
            PositionFlags | User32.SetWindowPosFlags.SWP_NOMOVE));
    }

    public void MaximizeWindow(nint handle) =>
        Check(User32.ShowWindowAsync(RequireWindow(handle), ShowWindowCommand.SW_MAXIMIZE));

    public void MinimizeWindow(nint handle) =>
        Check(User32.ShowWindowAsync(RequireWindow(handle), ShowWindowCommand.SW_MINIMIZE));

    public void RestoreWindow(nint handle) =>
        Check(User32.ShowWindowAsync(RequireWindow(handle), ShowWindowCommand.SW_RESTORE));

    public void CloseWindow(nint handle) =>
        Check(User32.PostMessage(RequireWindow(handle), (uint)User32.WindowMessage.WM_CLOSE, 0, 0));

    public void LockWorkstation() => Check(User32.LockWorkStation());

    private static void Check(bool success)
    {
        if (!success) throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    private static MMDevice DefaultPlaybackDevice()
    {
        using var enumerator = new MMDeviceEnumerator();
        return enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
    }

    public int MasterVolume
    {
        get
        {
            using var device = DefaultPlaybackDevice();
            return (int)MathF.Round(device.AudioEndpointVolume.MasterVolumeLevelScalar * 100);
        }
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, 100);
            using var device = DefaultPlaybackDevice();
            device.AudioEndpointVolume.MasterVolumeLevelScalar = value / 100f;
        }
    }

    public bool Muted
    {
        get
        {
            using var device = DefaultPlaybackDevice();
            return device.AudioEndpointVolume.Mute;
        }
        set
        {
            using var device = DefaultPlaybackDevice();
            device.AudioEndpointVolume.Mute = value;
        }
    }

    public async Task RecycleFileAsync(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!Path.IsPathFullyQualified(path) || !char.IsAsciiLetter(path[0]) ||
            path.AsSpan(2).Contains(Path.VolumeSeparatorChar))
            throw new ArgumentException("Expected a full local file path.", nameof(path));
        path = Path.GetFullPath(path);
        if (new DriveInfo(path).DriveType != DriveType.Fixed)
            throw new NotSupportedException("Recycling requires a local fixed drive.");

        // Use the Shell STA and its recycle-only operation, never a best-effort delete.
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new ArgumentException("Expected a single regular file.", nameof(path));
            IShellItem? file = null, parent = null, bin = null, recycled = null;
            ITransferSource? transfer = null;
            try
            {
                file = SHCreateItemFromParsingName<IShellItem>(path) ?? throw new IOException("Cannot resolve the Shell item.");
                parent = file.GetParent();
                transfer = parent.BindToHandler<ITransferSource>(null, BHID.BHID_Transfer);
                bin = SHGetKnownFolderItem<IShellItem>(KNOWNFOLDERID.FOLDERID_RecycleBinFolder)
                    ?? throw new IOException("The Shell recycle bin is unavailable.");
                ct.ThrowIfCancellationRequested();
                transfer.RecycleItem(file, bin, TRANSFER_SOURCE_FLAGS.TSF_NORMAL, out recycled).ThrowIfFailed();
                if (recycled is null) throw new IOException("The Shell did not return a recycled item.");
            }
            finally
            {
                if (recycled is not null) Marshal.ReleaseComObject(recycled);
                if (bin is not null) Marshal.ReleaseComObject(bin);
                if (transfer is not null) Marshal.ReleaseComObject(transfer);
                if (parent is not null) Marshal.ReleaseComObject(parent);
                if (file is not null) Marshal.ReleaseComObject(file);
            }
        }, DispatcherPriority.Normal, ct);
    }
}
