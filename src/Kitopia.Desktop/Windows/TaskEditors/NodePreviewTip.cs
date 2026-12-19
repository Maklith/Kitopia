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

    public static readonly StyledProperty<ScenarioInspection?> InspectionProperty =
        AvaloniaProperty.Register<NodePreviewTip, ScenarioInspection?>(nameof(Inspection));

    public ScenarioInspection? Inspection
    {
        get => GetValue(InspectionProperty);
        set => SetValue(InspectionProperty, value);
    }

    public static readonly StyledProperty<bool> IsDebuggingProperty =
        AvaloniaProperty.Register<NodePreviewTip, bool>(nameof(IsDebugging));

    public bool IsDebugging
    {
        get => GetValue(IsDebuggingProperty);
        set => SetValue(IsDebuggingProperty, value);
    }

    public bool Expanded { get; set; }
    private readonly TextBlock _heading = new() { FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _source = new() { FontSize = 12, Opacity = 0.75, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _caption = new() { FontSize = 12, Opacity = 0.75 };
    private readonly Image _image = new() { MaxWidth = 256, MaxHeight = 200, Stretch = Stretch.Uniform };
    private readonly TextBlock _summary = new() { TextWrapping = TextWrapping.Wrap, MaxLines = 10, TextTrimming = TextTrimming.CharacterEllipsis };

    public NodePreviewTip()
    {
        MaxWidth = 320;
        Spacing = 6;
        Children.Add(_heading);
        Children.Add(_caption);
        Children.Add(_image);
        Children.Add(_summary);
        Children.Add(_source);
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
        if ((change.Property == SnapshotProperty || change.Property == InspectionProperty || change.Property == IsVisibleProperty ||
             change.Property == DataContextProperty || change.Property == IsDebuggingProperty) && this.IsAttachedToVisualTree()) Refresh();
    }

    private void Refresh()
    {
        var inspection = IsVisible ? Inspection : null;
        var port = DataContext is ConnectorItem connector ? inspection?.Port(connector) : null;
        var snapshot = port?.Preview ?? (DataContext is ScenarioMethodNode method && inspection != null
            ? inspection.Pinned(method) : IsDebugging ? null : Snapshot);
        _caption.Text = snapshot?.Caption;
        _caption.IsVisible = snapshot?.Caption != null;
        _heading.IsVisible = port != null;
        _heading.Text = port == null ? null : $"{port.Name} · {port.TypeName}";
        _source.IsVisible = port?.Source != null;
        _source.Text = port?.Source;
        if (Expanded)
        {
            Spacing = 2;
            _caption.TextWrapping = TextWrapping.Wrap;
            MaxWidth = double.PositiveInfinity;
            _image.MaxWidth = 680;
            _image.MaxHeight = 460;
            _summary.MaxLines = 0;
        }
        var previous = _image.Source as Bitmap;
        using var stream = IsVisible && snapshot?.Thumbnail is { } bytes ? new MemoryStream(bytes, false) : null;
        _image.Source = stream is null ? null : new Bitmap(stream);
        previous?.Dispose();
        _image.IsVisible = _image.Source != null;
        _summary.Text = snapshot == null ? Lang.Get("lang.kitopia.nodes.empty") :
            Expanded || port != null ? snapshot.Detail : snapshot.Summary;
    }
}
