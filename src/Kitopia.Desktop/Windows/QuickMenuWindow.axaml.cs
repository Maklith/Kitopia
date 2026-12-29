using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Kitopia.Desktop.Features.QuickMenu;
using Kitopia.Desktop.ViewModels;
using PluginCore;

namespace Kitopia.Desktop.Windows;

internal partial class QuickMenuWindow : Window
{
    private readonly Func<QuickMenuAction, bool, Task> _run;
    private readonly Action<string?> _edit;
    private PixelPoint? _anchor;
    private readonly double _preferredWidth;

    internal QuickMenuWindow(QuickMenuLayout layout, string processName, bool hasSelectedFiles,
        IActionRegistry actionRegistry, Func<QuickMenuAction, bool, Task> run, Action<string?> edit)
    {
        _run = run;
        _edit = edit;
        ApplicationSection = new QuickMenuSectionViewModel(
            processName, layout.GetApplicationActions(processName), hasSelectedFiles, actionRegistry);

        InitializeComponent();
        _preferredWidth = Width;
        DataContext = this;
        Deactivated += (_, _) => Close();
        SizeChanged += (_, _) => Reposition();
        ScalingChanged += (_, _) => Reposition();
    }

    internal QuickMenuSectionViewModel ApplicationSection { get; }

    internal void ShowAt(PixelPoint point)
    {
        _anchor = point;
        Reposition();
        Show();
        Focus();
    }

    private void Reposition()
    {
        if (_anchor is not { } anchor || Screens.ScreenFromPoint(anchor) is not { } screen) return;

        var area = screen.WorkingArea;
        var scale = screen.Scaling;
        var width = Math.Min(_preferredWidth, area.Width / scale);
        var maxHeight = area.Height / scale;
        if (Width != width) Width = width;
        if (MaxHeight != maxHeight) MaxHeight = maxHeight;

        var height = ClientSize.Height;
        if (!IsVisible && Content is Control content)
        {
            content.Measure(new Size(width, maxHeight));
            height = content.DesiredSize.Height;
        }

        var position = WindowPlacement.BesidePoint(anchor, area, scale, new Size(width, height), RenderScaling);
        if (Position != position) Position = position;
    }

    internal void DismissOnOutsidePress(PixelPoint point)
    {
        if (IsVisible && Content is Control surface && !new Avalonia.Rect(surface.Bounds.Size).Contains(surface.PointToClient(point)))
            Close();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!e.Handled && e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
        }
    }

    private void Section_OnPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (e.Delta.Y != 0 && sender is Control { DataContext: QuickMenuSectionViewModel section })
            e.Handled = section.TurnPage(e.Delta.Y < 0 ? 1 : -1);
    }

    private async void Run_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: QuickMenuTile { IsAvailable: true } tile, Tag: QuickMenuSectionViewModel section }
            || !IsVisible) return;
        var wasActive = IsActive;
        Close();
        await _run(tile.Action, wasActive);
    }

    private void Edit_OnClick(object? sender, RoutedEventArgs e)
    {
        var section = (sender as Control)?.DataContext as QuickMenuSectionViewModel ?? ApplicationSection;
        Close();
        _edit(section.ProcessName);
    }
}
