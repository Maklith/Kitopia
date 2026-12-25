using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Kitopia.Desktop.Features.Services;
using Kitopia.Desktop.Services;
using PluginCore.Notifications;
using Serilog;

namespace Kitopia.Desktop.Controls;

/// <summary>
/// Renders non-blocking L2 window-level feedback banners inside an owning window.
/// </summary>
public sealed partial class WindowFeedbackHost : UserControl
{
    private static readonly ILogger Logger = LogManager.Logger.ForContext<WindowFeedbackHost>();
    private const int MaxVisibleBanners = 3;
    private readonly ObservableCollection<NotificationItemViewModel> _items = [];
    private readonly Dictionary<Guid, DispatcherTimer> _timers = [];
    private Window? _owner;

    public WindowFeedbackHost()
    {
        InitializeComponent();
        BannerItemsControl.ItemsSource = _items;
    }

    public int ActiveCount => _items.Count;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (TopLevel.GetTopLevel(this) is Window window)
        {
            _owner = window;
            WindowFeedbackService.Register(window, this);
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_owner is not null)
        {
            WindowFeedbackService.Unregister(_owner, this);
            _owner = null;
        }

        Clear();
        base.OnDetachedFromVisualTree(e);
    }

    public void Show(NotificationMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => Show(message));
            return;
        }

        while (_items.Count >= MaxVisibleBanners)
        {
            Dismiss(_items[0].Id);
        }

        var id = Guid.NewGuid();
        var clickAction = message.OnClick is { } onClick
            ? () =>
            {
                try
                {
                    onClick.Invoke();
                }
                catch (Exception ex)
                {
                    Logger.Error(ex, "Window feedback click callback failed, id={NotificationId}", id);
                }

                if (message.DismissOnClick)
                {
                    Dismiss(id);
                }
            }
            : (Action?)null;
        var item = new NotificationItemViewModel(id, message, () => Dismiss(id), clickAction);
        foreach (var action in message.Actions)
        {
            var snapshot = action;
            item.Actions.Add(new NotificationActionViewModel(snapshot.Label, snapshot.IsPrimary, () =>
            {
                try
                {
                    snapshot.Callback?.Invoke();
                }
                catch (Exception ex)
                {
                    Logger.Error(ex, "Window feedback action failed, id={NotificationId}", id);
                }

                if (snapshot.DismissOnClick)
                {
                    Dismiss(id);
                }
            }));
        }

        _items.Add(item);
        UpdateHitTestVisibility();

        if (message.Duration is { } delay && delay > TimeSpan.Zero)
        {
            var timer = new DispatcherTimer(delay, DispatcherPriority.Background, (_, _) => Dismiss(id));
            _timers[id] = timer;
            timer.Start();
        }
    }

    public void Dismiss(Guid id)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => Dismiss(id));
            return;
        }

        if (_timers.Remove(id, out var timer))
        {
            timer.Stop();
        }

        for (var i = 0; i < _items.Count; i++)
        {
            if (_items[i].Id != id) continue;
            var removed = _items[i];
            _items.RemoveAt(i);
            UpdateHitTestVisibility();
            InvokeDismiss(removed);
            return;
        }
    }

    public void Clear()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(Clear);
            return;
        }

        foreach (var timer in _timers.Values)
        {
            timer.Stop();
        }

        _timers.Clear();
        var removed = _items.Count == 0 ? [] : new NotificationItemViewModel[_items.Count];
        if (_items.Count > 0)
        {
            _items.CopyTo(removed, 0);
        }

        _items.Clear();
        UpdateHitTestVisibility();

        foreach (var item in removed)
        {
            InvokeDismiss(item);
        }
    }

    private static void InvokeDismiss(NotificationItemViewModel item)
    {
        try
        {
            item.OnDismiss?.Invoke();
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Window feedback dismiss callback failed, id={NotificationId}", item.Id);
        }
    }

    private void OnBannerPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control { DataContext: NotificationItemViewModel item } ||
            !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        if (e.Source is Button ||
            e.Source is Visual visual && visual.FindAncestorOfType<Button>() is not null)
        {
            return;
        }

        if (item.ClickCommand?.CanExecute(null) == true)
        {
            item.ClickCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void UpdateHitTestVisibility()
    {
        IsHitTestVisible = _items.Count > 0;
    }
}
