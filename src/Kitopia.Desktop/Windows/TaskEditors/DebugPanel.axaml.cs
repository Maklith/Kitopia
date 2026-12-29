using System.Linq;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Kitopia.Desktop.Features.CustomScenario;
using Microsoft.Extensions.DependencyInjection;
using NodifyM.Avalonia.Controls;
using PluginCore;

namespace Kitopia.Desktop.Windows.TaskEditors;

public partial class DebugPanel : UserControl
{
    public DebugPanel() => InitializeComponent();

    private void Locate(object? sender, RoutedEventArgs args)
    {
        if (sender is not Button { Tag: ScenarioNodeBase node } || TopLevel.GetTopLevel(this) is not TaskEditor window ||
            window.FindControl<NodifyEditor>("Editor") is not { } editor) return;
        var view = editor.GetVisualDescendants().OfType<BaseNode>().FirstOrDefault(n => n.DataContext == node);
        if (view == null) return;
        var center = new Avalonia.Rect(node.Location, view.Bounds.Size).Center;
        editor.ViewTranslateTransform.X = editor.OffsetX = editor.Bounds.Width / editor.Zoom / 2 - center.X;
        editor.ViewTranslateTransform.Y = editor.OffsetY = editor.Bounds.Height / editor.Zoom / 2 - center.Y;
    }

    private void Copy(object? sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: DebugValue { Preview.CopyText: { } text } })
            ServiceManager.Services?.GetService<IClipboardService>()?.SetText(text);
    }
}
