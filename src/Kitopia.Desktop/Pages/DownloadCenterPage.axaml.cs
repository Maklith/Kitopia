using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Kitopia.Desktop.Features.Services.Downloads;
using Kitopia.Desktop.Features.ViewModel.Pages;
using Kitopia.Feature.Downloads;

namespace Kitopia.Desktop.Pages;

public partial class DownloadCenterPage : UserControl
{
    private Visual[] _ancestors = [];
    private DownloadManager? _manager;
    private readonly DispatcherTimer _settledRefresh = new() { Interval = TimeSpan.FromMilliseconds(150) };

    public DownloadCenterPage()
    {
        InitializeComponent();
        _settledRefresh.Tick += (_, _) =>
        {
            _settledRefresh.Stop();
            Refresh();
        };
        AttachedToVisualTree += (_, _) =>
        {
            _ancestors = this.GetSelfAndVisualAncestors().ToArray();
            foreach (var visual in _ancestors) visual.PropertyChanged += OnVisibilityChanged;
            UpdateSubscription();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            foreach (var visual in _ancestors) visual.PropertyChanged -= OnVisibilityChanged;
            _ancestors = [];
            UpdateSubscription();
        };
    }

    private void OnVisibilityChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty || e.Property == Window.WindowStateProperty)
            UpdateSubscription();
    }

    private void UpdateSubscription()
    {
        var visible = _ancestors.Length > 0 && _ancestors.All(visual =>
            visual.IsVisible && visual is not Window { WindowState: WindowState.Minimized });
        if (visible == (_manager is not null)) return;

        if (visible)
        {
            try
            {
                _manager = DesktopDownloads.Manager;
            }
            catch (Exception error)
            {
                if (DataContext is DownloadCenterPageViewModel viewModel)
                    viewModel.InitializationError = error.Message;
                return;
            }
            _manager.Changed += OnDownloadsChanged;
            Refresh();
            _settledRefresh.Start();
        }
        else
        {
            _settledRefresh.Stop();
            _manager!.Changed -= OnDownloadsChanged;
            _manager = null;
        }
    }

    private void OnDownloadsChanged() => Dispatcher.UIThread.Post(() =>
    {
        if (_manager is null) return;
        Refresh();
        // The manager can throttle the final state change after a progress event.
        _settledRefresh.Stop();
        _settledRefresh.Start();
    }, DispatcherPriority.Background);

    private void Refresh()
    {
        if (_manager is not null && DataContext is DownloadCenterPageViewModel viewModel)
            viewModel.UpdateTasks(_manager.Tasks);
    }
}
