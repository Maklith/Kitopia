using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.VisualTree;
using Irihi.Avalonia.Shared.Contracts;
using Ursa.Controls;

namespace Kitopia.Desktop.Features.UI.UiControls.Plugin;

public partial class PluginDetail : UserControl
{
    public static readonly FuncValueConverter<double, double> DialogExtent = new(length => Math.Max(0, length - 40));

    public static AvaloniaProperty<Control> ContentProperty =
        AvaloniaProperty.Register<PluginDetail, Control>(nameof(Content));

    public Control Content
    {
        get => (Control)GetValue(ContentProperty);
        set => SetValue(ContentProperty, value);
    }


    public PluginDetail()
    {
        InitializeComponent();
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        // Ursa repositions the dialog using its previous bounds when the host resizes.
        if (this.FindAncestorOfType<DialogControlBase>() is { } dialog &&
            dialog.GetVisualParent() is OverlayDialogHost host)
        {
            Canvas.SetLeft(dialog, (host.Bounds.Width - dialog.DesiredSize.Width) / 2);
            Canvas.SetTop(dialog, (host.Bounds.Height - dialog.DesiredSize.Height) / 2);
        }
    }

    private void CloseButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (DataContext is IDialogContext dialogContext)
        {
            dialogContext.Close();
        }
        else
        {
            this.FindAncestorOfType<DialogControlBase>()?.Close();
        }
    }
}
