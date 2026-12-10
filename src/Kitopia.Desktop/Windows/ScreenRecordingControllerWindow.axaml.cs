using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;

namespace Kitopia.Desktop.Windows;

public partial class ScreenRecordingControllerWindow : Window
{
    private bool _stopRequested;
    private readonly DispatcherTimer _timer;
    private readonly Stopwatch _clock;
    private readonly Func<Task> _stop;

    public ScreenRecordingControllerWindow(Stopwatch clock, Func<Task> stop)
    {
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(stop);
        InitializeComponent();
        _clock = clock;
        _stop = stop;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _timer.Tick += (_, _) => ElapsedText.Text = _clock.Elapsed.ToString(@"hh\:mm\:ss");
        _timer.Start();
        Closed += (_, _) =>
        {
            _timer.Stop();
            if (!_stopRequested) _ = _stop();
        };
    }

    private async void StopButton_OnClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        StopButton.IsEnabled = false;
        _stopRequested = true;
        _clock.Stop();
        await _stop();
        Close();
    }
}
