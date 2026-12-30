using System;
using System.Threading.Tasks;
using System.Threading;
using Avalonia.Threading;
using Kitopia.Desktop.Features.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;

namespace Kitopia.Desktop.Services;

public class ScreenCaptureWindow(IScreenCaptureManager? screenCaptureManager = null) : IScreenCaptureWindow
{
    public void CaptureScreen() => CreateCaptureWindow().Show();

    public void RequestUserSelectScreenInfo(Action<ScreenCaptureInfo> action)
    {
        Dispatcher.UIThread.Invoke(() =>
        {
            var window = CreateCaptureWindow();
            window.SetToSelectMode(action.Invoke);
            window.Show();
        });
    }

    public void RequestUserSelectScreenBytes(Action<ScreenCaptureResult> action, Action cancle)
    {
        Dispatcher.UIThread.Invoke(() =>
        {
            var window = CreateCaptureWindow();
            window.SetToSelectBytesMode(action.Invoke, cancle);
            window.Show();
        });
    }

    private Windows.ScreenCaptureWindow CreateCaptureWindow()
    {
        var manager = screenCaptureManager ?? ServiceManager.RequiredServices.GetRequiredService<IScreenCaptureManager>();
        if (manager is IScreenCapturePreview preview && preview.GetPreviewScreens() is { Count: > 0 } screens)
            return new Windows.ScreenCaptureWindow(screens, preview);

        var results = manager.CaptureAllScreenBytes();
        try
        {
            // The window copies the pixels into its own bitmap during construction.
            return new Windows.ScreenCaptureWindow(results);
        }
        finally
        {
            foreach (var result in results)
                result.Source?.Dispose();
        }
    }

    public async Task<ScreenCaptureResult> RequestUserSelectScreenBytesAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var completion = new TaskCompletionSource<ScreenCaptureResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        Windows.ScreenCaptureWindow? window = null;
        using var registration = cancellationToken.Register(() =>
        {
            if (completion.TrySetCanceled(cancellationToken))
                Dispatcher.UIThread.Post(() => window?.Close());
        });
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (completion.Task.IsCompleted) return;
            window = CreateCaptureWindow();
            window.SetToSelectBytesMode(result =>
            {
                if (!completion.TrySetResult(result)) result.Source?.Dispose();
            }, () => completion.TrySetCanceled());
            window.Show();
        });
        return await completion.Task.ConfigureAwait(false);
    }

    public async Task<ScreenCaptureInfo> GetScreenCaptureInfo()
    {
        return new ScreenCaptureInfo();
    }
}
