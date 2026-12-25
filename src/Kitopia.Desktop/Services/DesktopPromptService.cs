using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Kitopia.Desktop.Controls;
using Kitopia.Desktop.Features.Services;
using Kitopia.Desktop.Features.Services.Interfaces;
using PluginCore.Notifications;
using Serilog;
using Ursa.Controls;

namespace Kitopia.Desktop.Services;

public sealed class DesktopPromptService : IPromptService
{
    private static readonly ILogger Logger = LogManager.Logger.ForContext<DesktopPromptService>();
    private readonly HashSet<Window> _activeDialogOwners = [];
    private bool _confirming;

    public async Task<bool> ConfirmAsync(Window owner, ConfirmationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(request);

        if (!Dispatcher.UIThread.CheckAccess() || _confirming || !owner.IsVisible ||
            cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        var confirmed = false;
        _confirming = true;
        try
        {
            var viewModel = new ModalPromptViewModel(new NoticeDialogRequest
            {
                Title = request.Title,
                Body = request.Body,
                Severity = request.Severity,
                CanLightDismiss = request.CanLightDismiss,
                Actions =
                [
                    new NotificationAction { Label = request.CancelLabel },
                    new NotificationAction
                    {
                        Label = request.ConfirmLabel,
                        IsPrimary = true,
                        Callback = () => confirmed = true
                    }
                ]
            });
            var completed = await ShowWithOwnerGuardAsync(owner, viewModel, cancellationToken);
            return confirmed && completed;
        }
        finally
        {
            _confirming = false;
        }
    }

    public async Task<string?> SelectOptionAsync(Window owner, SelectionPromptRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(request);

        if (!Dispatcher.UIThread.CheckAccess() || !owner.IsVisible || cancellationToken.IsCancellationRequested)
        {
            return null;
        }

        string? selected = null;
        var viewModel = new ModalPromptViewModel(request, value => selected = value);
        var completed = await ShowWithOwnerGuardAsync(owner, viewModel, cancellationToken);
        return completed ? selected : null;
    }

    public async Task ShowDialogAsync(Window owner, NoticeDialogRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(request);

        if (!Dispatcher.UIThread.CheckAccess() || !owner.IsVisible || cancellationToken.IsCancellationRequested ||
            !_activeDialogOwners.Add(owner))
        {
            return;
        }

        try
        {
            var viewModel = new ModalPromptViewModel(request);
            await ShowWithOwnerGuardAsync(owner, viewModel, cancellationToken);
        }
        finally
        {
            _activeDialogOwners.Remove(owner);
        }
    }

    private static async Task<bool> ShowWithOwnerGuardAsync(Window owner, ModalPromptViewModel viewModel,
        CancellationToken cancellationToken)
    {
        if (!owner.GetVisualDescendants().OfType<OverlayDialogHost>().Any(host => host.HostId is null))
        {
            Logger.Warning("Overlay dialog host unavailable for owner {WindowType}", owner.GetType().Name);
            return false;
        }

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        void OnOwnerChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
        {
            // Closing the desktop to the tray hides the owner without closing it.
            if (args.Property == Visual.IsVisibleProperty && !owner.IsVisible)
            {
                lifetime.Cancel();
            }
        }

        owner.PropertyChanged += OnOwnerChanged;
        try
        {
            var options = new OverlayDialogOptions
            {
                TopLevelHashCode = owner.GetHashCode(),
                CanLightDismiss = viewModel.CanLightDismiss,
                CanDragMove = false,
                HorizontalAnchor = HorizontalPosition.Center,
                IsCloseButtonVisible = false,
            };

            var dialog = OverlayDialog.ShowCustomAsync<ModalPromptContent, ModalPromptViewModel, object>(
                viewModel,
                null,
                options);
            try
            {
                await dialog.WaitAsync(lifetime.Token);
            }
            catch (OperationCanceledException)
            {
                viewModel.Close();
                throw;
            }

            return !lifetime.IsCancellationRequested && owner.IsVisible;
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            Logger.Warning("Modal prompt unavailable: {Type}", ex.GetType().Name);
            return false;
        }
        finally
        {
            owner.PropertyChanged -= OnOwnerChanged;
        }
    }
}
