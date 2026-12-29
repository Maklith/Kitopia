using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;
using Kitopia.Desktop.Features.Services;
using Kitopia.Desktop.Features.Services.Interfaces;
#if WINDOWS
using Kitopia.Desktop.Platform.Windows;
#endif
using Kitopia.Feature.Localization;
using PluginCore.Notifications;
using Serilog;

namespace Kitopia.Desktop.Services;

public sealed class DesktopNotificationService : INotificationService, INotificationLifecycle, INotificationInbox
{
    private static readonly TimeSpan CloseAnimationDuration = TimeSpan.FromMilliseconds(300);
    private static readonly ILogger Logger = LogManager.Logger.ForContext<DesktopNotificationService>();
    private readonly NotificationHostViewModel _hostViewModel = new();
    private readonly Dictionary<Guid, NotificationItemViewModel> _items = [];
    private readonly Dictionary<Guid, DispatcherTimer> _autoCloseTimers = [];
    private readonly Dictionary<Guid, DispatcherTimer> _closingTimers = [];
    private readonly Dictionary<Guid, TaskCompletionSource<bool>> _dismissedTcsMap = [];
    private readonly NotificationInboxViewModel _inboxViewModel;
    private readonly DispatcherTimer _trayBlinkTimer = new(DispatcherPriority.Background, Dispatcher.UIThread)
        { Interval = TimeSpan.FromMilliseconds(500) };

    private DesktopNotificationWindow? _notificationWindow;
    private NotificationInboxWindow? _inboxWindow;
    private WindowIcon? _trayNormalIcon;
    private WindowIcon? _trayNotifyIcon;
    private WindowIcon? _trayEmptyIcon;
    private volatile bool _isShutdown;
    private bool _trayBlinkPhaseVisible = true;

    private const int MaxInboxQueueSize = 20;
    private const string TrayDefaultToolTip = "Kitopia.Desktop";
    private static readonly Uri TrayNormalIconUri = new("avares://Kitopia.Desktop/Assets/icon.ico");
    private static readonly Uri TrayNotifyIconUri = new("avares://Kitopia.Desktop/Assets/icon_notify.ico");
    private static readonly Uri TrayEmptyIconUri = new("avares://Kitopia.Desktop/Assets/icon_empty.ico");

    public DesktopNotificationService()
    {
        _inboxViewModel = new NotificationInboxViewModel(ClearUnread);
        _trayBlinkTimer.Tick += (_, _) => BlinkTrayIconOnUiThread();
    }

    public bool HasUnread => Dispatcher.UIThread.CheckAccess()
        ? _inboxViewModel.HasNotifications
        : Dispatcher.UIThread.Invoke(() => _inboxViewModel.HasNotifications);

    public void Initialize()
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            InitializeOnUiThread();
        }
        else
        {
            Dispatcher.UIThread.Invoke(InitializeOnUiThread);
        }
    }

    public void Shutdown()
    {
        try
        {
            if (Dispatcher.UIThread.CheckAccess())
            {
                ShutdownOnUiThread();
            }
            else
            {
                Dispatcher.UIThread.Invoke(ShutdownOnUiThread);
            }
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "Shutdown notification service failed");
        }
    }

    public Task NotifyAsync(string title, string body, NotificationSeverity severity = NotificationSeverity.Info)
    {
        return NotifyAsync(new NotificationMessage
        {
            Title = title,
            Body = body,
            Severity = severity,
            Duration = NotificationMessage.GetDefaultDuration(severity)
        });
    }

    public Task NotifyAsync(NotificationMessage message) => NotifyAsync(message, CancellationToken.None);

    internal async Task NotifyAsync(NotificationMessage message, CancellationToken lifetime)
    {
        ArgumentNullException.ThrowIfNull(message);
        Logger.Debug("NotifyAsync called: title={Title}, severity={Severity}", message.Title, message.Severity);
        if (_isShutdown)
        {
            return;
        }

        try
        {
            if (Dispatcher.UIThread.CheckAccess())
            {
                await ShowAndWaitDismissOnUiThread(message, lifetime);
            }
            else
            {
                await Dispatcher.UIThread.InvokeAsync(() => ShowAndWaitDismissOnUiThread(message, lifetime));
            }
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to show notification");
        }
        finally
        {
            try
            {
                message.OnDismiss?.Invoke();
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "Failed to execute notification dismiss callback");
            }
        }
    }

    public INotificationProgress StartProgress(string title, string body,
        NotificationSeverity severity = NotificationSeverity.Info,
        double initialPercent = 0,
        bool isIndeterminate = false)
    {
        if (_isShutdown)
        {
            return NoopNotificationProgress.Instance;
        }

        var message = new NotificationMessage
        {
            Title = title,
            Body = body,
            Severity = severity,
            Duration = null
        };
        var id = ShowAndReturnId(message, showProgress: true,
            progressPercent: isIndeterminate ? null : ClampPercent(initialPercent),
            isIndeterminate: isIndeterminate);
        return id == Guid.Empty ? NoopNotificationProgress.Instance : new NotificationProgressHandle(this, id);
    }

    public bool OpenLatestUnread()
    {
        return Dispatcher.UIThread.CheckAccess()
            ? OpenLatestUnreadOnUiThread()
            : Dispatcher.UIThread.Invoke(OpenLatestUnreadOnUiThread);
    }

    public bool ToggleInboxWindow()
    {
        return Dispatcher.UIThread.CheckAccess()
            ? ToggleInboxWindowOnUiThread()
            : Dispatcher.UIThread.Invoke(ToggleInboxWindowOnUiThread);
    }

    public void ClearUnread()
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            ClearUnreadOnUiThread();
            return;
        }

        Dispatcher.UIThread.Post(ClearUnreadOnUiThread);
    }

    private void InitializeOnUiThread()
    {
        if (_notificationWindow is not null || _isShutdown)
        {
            return;
        }

        _notificationWindow = new DesktopNotificationWindow
        {
            DataContext = _hostViewModel
        };
        _notificationWindow.Show();
        _notificationWindow.Hide();
    }

    private async Task ShowAndWaitDismissOnUiThread(NotificationMessage message, CancellationToken lifetime)
    {
        var id = AddOnUiThread(message, ShouldSuppressForFullScreenOnUiThread(),
            showProgress: false, progressPercent: null, isIndeterminate: false);
        if (!_dismissedTcsMap.TryGetValue(id, out var tcs)) return;

        using var registration = lifetime.CanBeCanceled ? lifetime.Register(() => Dismiss(id)) : default;
        await tcs.Task;
    }

    private Guid ShowAndReturnId(NotificationMessage message, bool showProgress,
        double? progressPercent, bool isIndeterminate)
    {
        try
        {
            return Dispatcher.UIThread.CheckAccess()
                ? AddOnUiThread(message, ShouldSuppressForFullScreenOnUiThread(), showProgress, progressPercent, isIndeterminate)
                : Dispatcher.UIThread.Invoke(() =>
                    AddOnUiThread(message, ShouldSuppressForFullScreenOnUiThread(), showProgress, progressPercent, isIndeterminate));
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to start progress notification");
            return Guid.Empty;
        }
    }

    private Guid AddOnUiThread(NotificationMessage message, bool suppressed,
        bool showProgress, double? progressPercent, bool isIndeterminate)
    {
        if (_isShutdown)
        {
            return Guid.Empty;
        }

        if (!suppressed)
        {
            InitializeOnUiThread();
        }

        var id = Guid.NewGuid();
        var item = CreateItemOnUiThread(id, message, showProgress, progressPercent, isIndeterminate);
        _items[id] = item;
        _dismissedTcsMap[id] = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        if (suppressed)
        {
            if (_inboxViewModel.Items.Count >= MaxInboxQueueSize)
            {
                FinalizeRemoveOnUiThread(_inboxViewModel.Items[^1].Id);
            }

            _inboxViewModel.Items.Insert(0, item);
            EnsureSuppressionIndicatorsOnUiThread();
        }
        else
        {
            _hostViewModel.Items.Add(item);
            ScheduleAutoCloseOnUiThread(id, message.Duration);
            UpdateHostWindowVisibilityOnUiThread();
        }

        return id;
    }

    private NotificationItemViewModel CreateItemOnUiThread(Guid id, NotificationMessage message,
        bool showProgress, double? progressPercent, bool isIndeterminate)
    {
        Action? clickAction = message.OnClick is null
            ? null
            : () => ExecuteClick(id, message.OnClick, message.DismissOnClick);
        var item = new NotificationItemViewModel(id, message, () => Dismiss(id), clickAction,
            showProgress, progressPercent, isIndeterminate);

        foreach (var action in message.Actions)
        {
            var snapshot = action;
            item.Actions.Add(new NotificationActionViewModel(snapshot.Label, snapshot.IsPrimary,
                () => ExecuteAction(id, snapshot)));
        }

        return item;
    }

    private bool ToggleInboxWindowOnUiThread()
    {
        if (!_inboxViewModel.HasNotifications)
        {
            return false;
        }

        if (_inboxWindow is null)
        {
            _inboxWindow = new NotificationInboxWindow
            {
                DataContext = _inboxViewModel
            };
        }

        if (_inboxWindow.IsVisible)
        {
            _inboxWindow.Hide();
            return true;
        }

        _inboxWindow.RepositionNearCursor();
        _inboxWindow.Show();
        _inboxWindow.Activate();
        return true;
    }

    private bool OpenLatestUnreadOnUiThread()
    {
        if (!_inboxViewModel.HasNotifications)
        {
            return false;
        }

        var command = _inboxViewModel.Items[0].ClickCommand;
        if (command?.CanExecute(null) != true)
        {
            return false;
        }

        command.Execute(null);
        return true;
    }

    private void ClearUnreadOnUiThread()
    {
        while (_inboxViewModel.HasNotifications)
        {
            FinalizeRemoveOnUiThread(_inboxViewModel.Items[^1].Id);
        }

        StopSuppressionIndicatorsOnUiThread();
    }

    private void EnsureSuppressionIndicatorsOnUiThread()
    {
        if (!_trayBlinkTimer.IsEnabled)
        {
            _trayBlinkPhaseVisible = true;
            if (GetPrimaryTrayIconOnUiThread() is { } trayIcon)
            {
                trayIcon.Icon = _trayNotifyIcon ??= CreateTrayIcon(TrayNotifyIconUri);
            }

            _trayBlinkTimer.Start();
        }

        UpdateTrayToolTipOnUiThread();
    }

    private void BlinkTrayIconOnUiThread()
    {
        if (!_inboxViewModel.HasNotifications)
        {
            StopSuppressionIndicatorsOnUiThread();
            return;
        }

        if (GetPrimaryTrayIconOnUiThread() is not { } trayIcon)
        {
            return;
        }

        _trayBlinkPhaseVisible = !_trayBlinkPhaseVisible;
        trayIcon.Icon = _trayBlinkPhaseVisible
            ? _trayNotifyIcon ??= CreateTrayIcon(TrayNotifyIconUri)
            : _trayEmptyIcon ??= CreateTrayIcon(TrayEmptyIconUri);
        UpdateTrayToolTipOnUiThread();
    }

    private void StopSuppressionIndicatorsOnUiThread()
    {
        if (_trayBlinkTimer.IsEnabled)
        {
            _trayBlinkTimer.Stop();
        }

        _trayBlinkPhaseVisible = true;
        if (GetPrimaryTrayIconOnUiThread() is not { } trayIcon)
        {
            return;
        }

        trayIcon.IsVisible = true;
        trayIcon.Icon = _trayNormalIcon ??= CreateTrayIcon(TrayNormalIconUri);
        trayIcon.ToolTipText = TrayDefaultToolTip;
    }

    private void UpdateTrayToolTipOnUiThread()
    {
        if (GetPrimaryTrayIconOnUiThread() is not { } trayIcon)
        {
            return;
        }

        if (!_inboxViewModel.HasNotifications)
        {
            trayIcon.ToolTipText = TrayDefaultToolTip;
            return;
        }

        var latest = _inboxViewModel.Items[0];
        var preview = !string.IsNullOrWhiteSpace(latest.Title) && !string.IsNullOrWhiteSpace(latest.Body)
            ? $"{latest.Title}: {latest.Body}"
            : !string.IsNullOrWhiteSpace(latest.Body) ? latest.Body : latest.Title;
        if (preview.Length > 32)
        {
            preview = preview[..32] + "...";
        }

        var blinkMark = _trayBlinkPhaseVisible ? Lang.Get("lang.kitopia.new_message") : "";
        trayIcon.ToolTipText = string.IsNullOrWhiteSpace(preview)
            ? $"{blinkMark}Kitopia.Desktop ({_inboxViewModel.Items.Count})"
            : $"{blinkMark}Kitopia.Desktop ({_inboxViewModel.Items.Count}) {preview}";
    }

    private static TrayIcon? GetPrimaryTrayIconOnUiThread()
    {
        var app = Application.Current;
        var icons = app is null ? null : TrayIcon.GetIcons(app);
        return icons is { Count: > 0 } ? icons[0] : null;
    }

    private static bool ShouldSuppressForFullScreenOnUiThread()
    {
#if WINDOWS
        return OperatingSystem.IsWindows() && WindowFullScreenDetector.IsForegroundFullScreen();
#else
        return false;
#endif
    }

    private void ExecuteAction(Guid id, NotificationAction action)
    {
        try
        {
            action.Callback?.Invoke();
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Notification action failed, id={NotificationId}", id);
        }

        if (action.DismissOnClick)
        {
            Dismiss(id);
        }
    }

    private void ExecuteClick(Guid id, Action clickCallback, bool dismissOnClick)
    {
        try
        {
            clickCallback.Invoke();
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Notification click callback failed, id={NotificationId}", id);
        }

        if (dismissOnClick)
        {
            Dismiss(id);
        }
    }

    private void UpdateHostWindowVisibilityOnUiThread()
    {
        if (_notificationWindow is null)
        {
            return;
        }

        if (_hostViewModel.Items.Count == 0)
        {
            if (_notificationWindow.IsVisible)
            {
                _notificationWindow.Hide();
            }

            return;
        }

        if (!_notificationWindow.IsVisible)
        {
            _notificationWindow.Show();
        }

        _notificationWindow.Reposition();
        _notificationWindow.ScrollToLatest();
    }

    private void Dismiss(Guid id)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            BeginDismissOnUiThread(id);
            return;
        }

        Dispatcher.UIThread.Post(() => BeginDismissOnUiThread(id));
    }

    private void BeginDismissOnUiThread(Guid id)
    {
        if (!_items.TryGetValue(id, out var item))
        {
            return;
        }

        StopTimer(_autoCloseTimers, id);
        if (item.IsClosing)
        {
            return;
        }

        item.IsClosing = true;
        item.IsTerminal = true;

        if (_inboxViewModel.Items.Contains(item))
        {
            FinalizeRemoveOnUiThread(id);
            return;
        }

        StopTimer(_closingTimers, id);
        var closeTimer = new DispatcherTimer(CloseAnimationDuration, DispatcherPriority.Background, (_, _) =>
        {
            StopTimer(_closingTimers, id);
            FinalizeRemoveOnUiThread(id);
        });
        _closingTimers[id] = closeTimer;
        closeTimer.Start();
    }

    private void FinalizeRemoveOnUiThread(Guid id)
    {
        if (!_items.Remove(id, out var item))
        {
            return;
        }

        StopTimer(_autoCloseTimers, id);
        StopTimer(_closingTimers, id);
        _hostViewModel.Items.Remove(item);

        if (_inboxViewModel.Items.Remove(item))
        {
            if (_inboxViewModel.HasNotifications)
            {
                UpdateTrayToolTipOnUiThread();
            }
            else
            {
                StopSuppressionIndicatorsOnUiThread();
            }
        }

        if (_dismissedTcsMap.Remove(id, out var tcs))
        {
            tcs.TrySetResult(true);
        }

        UpdateHostWindowVisibilityOnUiThread();
    }

    private void ScheduleAutoCloseOnUiThread(Guid id, TimeSpan? delay)
    {
        StopTimer(_autoCloseTimers, id);

        // Suppressed notifications stay in the inbox until the user handles or clears them.
        if (_items.TryGetValue(id, out var item) && _inboxViewModel.Items.Contains(item))
        {
            return;
        }

        if (!delay.HasValue || delay.Value <= TimeSpan.Zero)
        {
            return;
        }

        var timer = new DispatcherTimer(delay.Value, DispatcherPriority.Background, (_, _) =>
        {
            StopTimer(_autoCloseTimers, id);
            BeginDismissOnUiThread(id);
        });
        _autoCloseTimers[id] = timer;
        timer.Start();
    }

    private void ReportProgress(Guid id, double? percent, string? body, string? title, bool? isIndeterminate)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            ReportProgressOnUiThread(id, percent, body, title, isIndeterminate);
            return;
        }

        Dispatcher.UIThread.Post(() => ReportProgressOnUiThread(id, percent, body, title, isIndeterminate));
    }

    private void ReportProgressOnUiThread(Guid id, double? percent, string? body, string? title, bool? isIndeterminate)
    {
        if (!TryGetActiveItemOnUiThread(id, out var item) || item.IsTerminal)
        {
            return;
        }

        StopTimer(_autoCloseTimers, id);
        item.ShowProgress = true;
        ApplyTitleAndBody(item, title, body);

        if (isIndeterminate.HasValue)
        {
            item.IsIndeterminate = isIndeterminate.Value;
        }

        if (percent.HasValue)
        {
            item.ProgressPercent = ClampPercent(percent.Value);
            if (!isIndeterminate.GetValueOrDefault())
            {
                item.IsIndeterminate = false;
            }
        }
        else if (isIndeterminate is true)
        {
            item.ProgressPercent = null;
        }
    }

    private void CompleteProgress(Guid id, string? body, string? title, TimeSpan? duration)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            CompleteProgressOnUiThread(id, body, title, duration);
            return;
        }

        Dispatcher.UIThread.Post(() => CompleteProgressOnUiThread(id, body, title, duration));
    }

    private void CompleteProgressOnUiThread(Guid id, string? body, string? title, TimeSpan? duration)
    {
        if (!TryGetActiveItemOnUiThread(id, out var item) || item.IsTerminal)
        {
            return;
        }

        item.IsTerminal = true;
        item.Severity = NotificationSeverity.Success;
        item.ShowProgress = true;
        item.IsIndeterminate = false;
        item.ProgressPercent = 100;
        ApplyTitleAndBody(item, title, body);
        ScheduleAutoCloseOnUiThread(id, duration ?? TimeSpan.FromSeconds(2));
    }

    private void FailProgress(Guid id, string? body, string? title, TimeSpan? duration)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            FailProgressOnUiThread(id, body, title, duration);
            return;
        }

        Dispatcher.UIThread.Post(() => FailProgressOnUiThread(id, body, title, duration));
    }

    private void FailProgressOnUiThread(Guid id, string? body, string? title, TimeSpan? duration)
    {
        if (!TryGetActiveItemOnUiThread(id, out var item) || item.IsTerminal)
        {
            return;
        }

        item.IsTerminal = true;
        item.Severity = NotificationSeverity.Error;
        item.IsIndeterminate = false;
        ApplyTitleAndBody(item, title, body);
        ScheduleAutoCloseOnUiThread(id, duration ?? TimeSpan.FromSeconds(5));
    }

    private bool TryGetActiveItemOnUiThread(Guid id, out NotificationItemViewModel item)
    {
        return _items.TryGetValue(id, out item!) && !item.IsClosing;
    }

    private static void ApplyTitleAndBody(NotificationItemViewModel item, string? title, string? body)
    {
        if (!string.IsNullOrWhiteSpace(title))
        {
            item.Title = title;
        }

        if (!string.IsNullOrWhiteSpace(body))
        {
            item.Body = body;
        }
    }

    private void ShutdownOnUiThread()
    {
        if (_isShutdown)
        {
            return;
        }

        _isShutdown = true;
        ClearUnreadOnUiThread();

        foreach (var timer in _autoCloseTimers.Values) timer.Stop();
        _autoCloseTimers.Clear();
        foreach (var timer in _closingTimers.Values) timer.Stop();
        _closingTimers.Clear();

        _items.Clear();
        _hostViewModel.Items.Clear();
        foreach (var tcs in _dismissedTcsMap.Values)
        {
            tcs.TrySetResult(true);
        }

        _dismissedTcsMap.Clear();

        if (_notificationWindow is not null)
        {
            if (_notificationWindow.IsVisible)
            {
                _notificationWindow.Hide();
            }

            _notificationWindow.Close();
            _notificationWindow = null;
        }

        _inboxWindow?.ClosePermanently();
        _inboxWindow = null;
    }

    private static void StopTimer(Dictionary<Guid, DispatcherTimer> timers, Guid id)
    {
        if (timers.Remove(id, out var timer))
        {
            timer.Stop();
        }
    }

    private static WindowIcon CreateTrayIcon(Uri assetUri)
    {
        using var stream = AssetLoader.Open(assetUri);
        return new WindowIcon(stream);
    }

    private static double ClampPercent(double percent) => Math.Clamp(percent, 0, 100);

    private sealed class NotificationProgressHandle(DesktopNotificationService service, Guid id) : INotificationProgress
    {
        private int _closed;

        public void Report(double? percent = null, string? body = null, string? title = null, bool? isIndeterminate = null)
        {
            if (Volatile.Read(ref _closed) == 1) return;
            service.ReportProgress(id, percent, body, title, isIndeterminate);
        }

        public void Complete(string? body = null, string? title = null, TimeSpan? duration = null)
        {
            if (Volatile.Read(ref _closed) == 1) return;
            service.CompleteProgress(id, body, title, duration);
        }

        public void Fail(string? body = null, string? title = null, TimeSpan? duration = null)
        {
            if (Volatile.Read(ref _closed) == 1) return;
            service.FailProgress(id, body, title, duration);
        }

        public void Dismiss()
        {
            if (Interlocked.Exchange(ref _closed, 1) == 1) return;
            service.Dismiss(id);
        }
    }

    private sealed class NoopNotificationProgress : INotificationProgress
    {
        public static INotificationProgress Instance { get; } = new NoopNotificationProgress();

        public void Report(double? percent = null, string? body = null, string? title = null, bool? isIndeterminate = null) { }

        public void Complete(string? body = null, string? title = null, TimeSpan? duration = null) { }

        public void Fail(string? body = null, string? title = null, TimeSpan? duration = null) { }

        public void Dismiss() { }
    }
}
