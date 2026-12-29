using System.Windows.Input;
using Avalonia;
using Avalonia.Controls.Primitives;

namespace Kitopia.Desktop.Controls;

public class DownloadButton : TemplatedControl
{
    public static readonly StyledProperty<bool> NeedDownloadProperty =
        AvaloniaProperty.Register<DownloadButton, bool>(nameof(NeedDownload), true);

    public static readonly StyledProperty<bool> CanDownloadProperty =
        AvaloniaProperty.Register<DownloadButton, bool>(nameof(CanDownload), true);

    public static readonly StyledProperty<ICommand?> DownloadCommandProperty =
        AvaloniaProperty.Register<DownloadButton, ICommand?>(nameof(DownloadCommand));

    public static readonly StyledProperty<ICommand?> CancelCommandProperty =
        AvaloniaProperty.Register<DownloadButton, ICommand?>(nameof(CancelCommand));

    public static readonly StyledProperty<bool> IsIndeterminateProperty =
        AvaloniaProperty.Register<DownloadButton, bool>(nameof(IsIndeterminate), true);

    public static readonly StyledProperty<bool> IsDownloadingProperty =
        AvaloniaProperty.Register<DownloadButton, bool>(nameof(IsDownloading), true);

    public static readonly StyledProperty<double> ProgressProperty =
        AvaloniaProperty.Register<DownloadButton, double>(nameof(Progress));


    public bool NeedDownload
    {
        get => GetValue(NeedDownloadProperty);
        set => SetValue(NeedDownloadProperty, value);
    }

    public bool CanDownload
    {
        get => GetValue(CanDownloadProperty);
        set => SetValue(CanDownloadProperty, value);
    }

    public ICommand? DownloadCommand
    {
        get => GetValue(DownloadCommandProperty);
        set => SetValue(DownloadCommandProperty, value);
    }

    public ICommand? CancelCommand
    {
        get => GetValue(CancelCommandProperty);
        set => SetValue(CancelCommandProperty, value);
    }

    public bool IsIndeterminate
    {
        get => GetValue(IsIndeterminateProperty);
        set => SetValue(IsIndeterminateProperty, value);
    }

    public bool IsDownloading
    {
        get => GetValue(IsDownloadingProperty);
        set => SetValue(IsDownloadingProperty, value);
    }

    public double Progress
    {
        get => GetValue(ProgressProperty);
        set => SetValue(ProgressProperty, value);
    }
}