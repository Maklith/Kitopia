using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.ViewModel.Pages.plugin;
using Kitopia.Desktop.Windows;

namespace Kitopia.Desktop.Controls;

public partial class ScreenRecordingToolbarControl : UserControl
{
    private Window? _owner;

    public ScreenRecordingToolbarControl()
    {
        InitializeComponent();
        Dependency = new PluginDependencyViewModel("kitopiaffmpeg", "[1.0.0,2.0.0)",
            "lang.kitopia.screen_recording_dependency_description", "Kitopia FFmpeg");
        DataContext = Dependency;
        AttachedToVisualTree += OnAttachedToVisualTree;
    }

    public PluginDependencyViewModel Dependency { get; }
    public event Action<ScreenRecordingSettings>? SettingsConfirmed;

    private void OnAttachedToVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        var owner = TopLevel.GetTopLevel(this) as Window;
        if (ReferenceEquals(owner, _owner)) return;
        if (_owner is not null) _owner.Closed -= OnOwnerClosed;
        _owner = owner;
        if (_owner is not null) _owner.Closed += OnOwnerClosed;
    }

    private void OnOwnerClosed(object? sender, EventArgs e)
    {
        if (_owner is not null) _owner.Closed -= OnOwnerClosed;
        _owner = null;
        Dependency.Dispose();
    }

    private async void RecordButton_OnClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (!Dependency.IsAvailable || _owner is null) return;
        var settings = await ScreenRecordingSettingsDialog.ShowAsync(_owner);
        if (settings is not null) SettingsConfirmed?.Invoke(settings);
    }
}
