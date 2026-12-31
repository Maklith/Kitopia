using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Kitopia.Desktop.Controls;
using Kitopia.Desktop.Converter;
using Kitopia.Desktop.Features.Services;
using Kitopia.Feature.Avalonia;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.ViewModel.Main;
using Kitopia.Feature.Avalonia.DeviceCommunication.ViewModels;
using Kitopia.Feature.Avalonia.DeviceCommunication.Views;
using Serilog;
using Ursa.Controls;

namespace Kitopia.Desktop.Windows;

public partial class MainWindow : UrsaWindow
{
    private static readonly ILogger Logger = LogManager.Logger.ForContext<MainWindow>();
    private readonly ViewLocator _pages = new();
    private DispatcherOperation? _pendingNavigation;
    private bool _routeChanged;
    private readonly PageEntrance _pageEntrance = new();
    private bool _initialShow = true;
    private bool _firstAutoHideCancelled;
    private bool _exitingFromOnboarding;
    private Func<MainWindowViewModel>? _createViewModel;

    internal MainWindow(Func<MainWindowViewModel> createViewModel) : this() => _createViewModel = createViewModel;

    public MainWindow()
    {
        InitializeComponent();

        Dispatcher.UIThread.UnhandledException += OnUnhandledException;
        Opened += FirstOpenEventHandler;
        Activated += OnActivationChanged;
        Deactivated += OnActivationChanged;
        Closed += (_, _) =>
        {
            Dispatcher.UIThread.UnhandledException -= OnUnhandledException;
            PageContentHost.PropertyChanged -= OnPageContentHostPropertyChanged;
            StopNavigation();
            PageContentHost.Content = null;
            _pages.Clear();
        };
        PageContentHost.PropertyChanged += OnPageContentHostPropertyChanged;

        IsVisible = false;
    }

    private static void OnUnhandledException(object? sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        Logger.Fatal(e.Exception, "");
    }

    protected override void IsVisibleChanged(AvaloniaPropertyChangedEventArgs e)
    {
        base.IsVisibleChanged(e);
        if (IsVisible) QueueNavigation();
        else StopNavigation();
    }

    private void OnPageContentHostPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != TagProperty) return;
        _routeChanged = true;
        if (IsVisible) QueueNavigation();
    }

    private void QueueNavigation()
    {
        if (PageContentHost.Tag is not string || _pendingNavigation is not null) return;
        // Let the selection render first. One operation reads the newest route, never a captured page.
        PageContentHost.IsHitTestVisible = false;
        _pendingNavigation = Dispatcher.UIThread.InvokeAsync(ShowLatestPage, DispatcherPriority.Background);
    }

    private void StopNavigation()
    {
        _pendingNavigation?.Abort();
        _pendingNavigation = null;
        _pageEntrance.Cancel();
    }

    private void ShowLatestPage()
    {
        _pendingNavigation = null;
        try
        {
            if (!IsVisible || PageContentHost.Tag is not string route) return;
            var routeChanged = _routeChanged;
            _routeChanged = false;
            var next = _pages.GetPage(route, routeChanged);
            if (ReferenceEquals(next, PageContentHost.Content))
            {
                // A coalesced chat → other → chat request never reattaches the chat page.
                if (next is DeviceCommunicationPage { DataContext: DeviceCommunicationPageViewModel chat })
                    chat.SyncDisplayContext();
                return;
            }
            PageContentHost.Content = next;
            if (next is not null && IsVisible && _pendingNavigation is null)
                _ = _pageEntrance.PlayAsync(PageContentHost);
            else
                _pageEntrance.Cancel();
        }
        catch (Exception exception)
        {
            Logger.Error(exception, "Unable to open page {Route}", PageContentHost.Tag);
        }
        finally
        {
            PageContentHost.IsHitTestVisible = _pendingNavigation is null;
        }
    }

    internal DeviceCommunicationPage? ChatPage =>
        Content as DeviceCommunicationPage ?? PageContentHost.Child as DeviceCommunicationPage;

    private void OnActivationChanged(object? sender, EventArgs e)
    {
        if (ChatPage?.DataContext is DeviceCommunicationPageViewModel viewModel)
        {
            viewModel.SyncDisplayContext();
        }
    }


    private void Window_OnClosing(object? sender, WindowClosingEventArgs e)
    {
        _pageEntrance.Cancel();
        if (ConfigManger.IsFirstRunSetupPending)
        {
            e.Cancel = true;
            if (!_exitingFromOnboarding && DataContext is MainWindowViewModel viewModel)
            {
                _exitingFromOnboarding = true;
                _ = viewModel.Exit();
            }
            return;
        }
        IsVisible = false;
        e.Cancel = true;
    }


    public override void Show()
    {
        // The lifetime shows a minimized owner once at startup. Its native handle is needed,
        // but navigation, account UI and the first page belong to the first user-visible show.
        var trayStartup = _initialShow && !_firstAutoHideCancelled &&
                          WindowState == WindowState.Minimized && !ConfigManger.IsFirstRunSetupPending;
        if (!trayStartup && _createViewModel is { } create)
        {
            DataContext = create();
            _createViewModel = null;
        }
        _initialShow = false;
        if (!trayStartup || !ShowActivated)
        {
            base.Show();
            return;
        }

        // Win32 requests foreground activation even for a minimized window.
        SetCurrentValue(ShowActivatedProperty, false);
        try
        {
            base.Show();
        }
        finally
        {
            SetCurrentValue(ShowActivatedProperty, true);
        }
    }

    internal void CancelFirstAutoHide()
    {
        _firstAutoHideCancelled = true;
        Opened -= FirstOpenEventHandler;
    }

    protected override void OnOpened(EventArgs e)
    {
        if (Motion.IsDisabled)
        {
            foreach (var host in this.GetVisualDescendants().OfType<OverlayDialogHost>())
                host.IsAnimationDisabled = true;
        }
        base.OnOpened(e);
    }

    private void FirstOpenEventHandler(object? o, EventArgs args)
    {
        Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (!_firstAutoHideCancelled && !ConfigManger.IsFirstRunSetupPending)
            {
                IsVisible = false;
            }
        });
        // Subsequent Show calls include direct requests from chat and the local command handler.
        Opened -= FirstOpenEventHandler;
    }


    private void TitleBarHost_OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        BeginMoveDrag(e);
    }
}
