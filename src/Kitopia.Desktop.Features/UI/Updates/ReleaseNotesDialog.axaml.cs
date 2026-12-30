using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Data.Converters;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.Services.Updates;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using Ursa.Controls;

namespace Kitopia.Desktop.Features.UI.Updates;

public partial class ReleaseNotesDialog : UserControl
{
    public static readonly FuncValueConverter<double, double> DialogWidthExtent =
        new(length => Math.Min(780, Math.Max(0, length - 40)));

    public static readonly FuncValueConverter<double, double> DialogHeightExtent =
        new(length => Math.Min(620, Math.Max(0, length - 40)));

    public ReleaseNotesDialog()
    {
        InitializeComponent();
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        // Keep the dialog centered inside the OverlayDialogHost when the main window resizes.
        if (this.FindAncestorOfType<DialogControlBase>() is { } dialog &&
            dialog.GetVisualParent() is OverlayDialogHost host)
        {
            Canvas.SetLeft(dialog, (host.Bounds.Width - dialog.DesiredSize.Width) / 2);
            Canvas.SetTop(dialog, (host.Bounds.Height - dialog.DesiredSize.Height) / 2);
        }
    }

    public static async Task<bool> ShowOnMainWindowAsync(ReleaseNotesDialogViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);

        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime
            {
                MainWindow: not null
            })
        {
            return false;
        }

        var opened = false;
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var navigation = ServiceManager.Services?.GetService<INavigationService>();
            if (navigation is not null && !navigation.Open("window/main").Success)
            {
                return;
            }

            opened = true;
            await ShowInMainWindowOverlayAsync(viewModel);
        });

        return opened;
    }

    public static Task ShowInMainWindowOverlayAsync(ReleaseNotesDialogViewModel viewModel) =>
        OverlayDialog.ShowCustomAsync<ReleaseNotesDialog, ReleaseNotesDialogViewModel, object>(
            viewModel,
            "LocalHost",
            new OverlayDialogOptions
            {
                CanLightDismiss = !viewModel.ShowUpdateActions,
                CanDragMove = false,
                IsCloseButtonVisible = false
            });
}
