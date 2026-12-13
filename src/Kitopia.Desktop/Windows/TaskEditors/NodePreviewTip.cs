using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Feature.Localization;

namespace Kitopia.Desktop.Windows.TaskEditors;

public sealed class NodePreviewTip : StackPanel
{
    public static readonly StyledProperty<ScenarioPreview?> SnapshotProperty =
        AvaloniaProperty.Register<NodePreviewTip, ScenarioPreview?>(nameof(Snapshot));

    public ScenarioPreview? Snapshot
    {
        get => GetValue(SnapshotProperty);
        set => SetValue(SnapshotProperty, value);
    }

    private readonly Image _image = new() { MaxWidth = 256, MaxHeight = 200, Stretch = Stretch.Uniform };
    private readonly TextBlock _summary = new() { TextWrapping = TextWrapping.Wrap, MaxLines = 10, TextTrimming = TextTrimming.CharacterEllipsis };

    public NodePreviewTip()
    {
        MaxWidth = 320;
        Spacing = 6;
        Children.Add(_image);
        Children.Add(_summary);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Refresh();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        (_image.Source as Bitmap)?.Dispose();
        _image.Source = null;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if ((change.Property == SnapshotProperty || change.Property == IsVisibleProperty) && this.IsAttachedToVisualTree()) Refresh();
    }

    private void Refresh()
    {
        var previous = _image.Source as Bitmap;
        using var stream = IsVisible && Snapshot?.Thumbnail is { } bytes ? new MemoryStream(bytes, false) : null;
        _image.Source = stream is null ? null : new Bitmap(stream);
        previous?.Dispose();
        _image.IsVisible = _image.Source != null;
        _summary.Text = Snapshot?.Summary ?? Lang.Get("lang.kitopia.nodes.empty");
    }
}
