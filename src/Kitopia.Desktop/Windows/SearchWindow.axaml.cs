using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Messaging;
using Kitopia.Desktop.Features.Search.ViewModels;
using Kitopia.Desktop.Features.Services;
using Kitopia.Desktop.Features.Services.Config;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.Config;
#if WINDOWS
using Kitopia.Desktop.Platform.Windows.AppTools;
#endif

namespace Kitopia.Desktop.Windows;

public partial class SearchWindow : Window
{
    private readonly double _preferredMaxHeight;
    private Screen? _placementScreen;
    private SearchViewItem? _focusedSearchItem;
    private PixelRect? _directorySearchArea;
    private bool _isShellOperationActive;
    private SearchWindowViewModel? _observedViewModel;
    private readonly DispatcherTimer _heightReleaseTimer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private bool _isHoldingPendingSemanticHeight;

    public SearchWindow()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, tx_BackspaceKeyDown, RoutingStrategies.Tunnel);
        var config = ConfigManger.Config;
        if (config is not null)
        {
            void ApplyWindowBorder() => WindowDecorations = config.hideSearchWindowBorder
                ? WindowDecorations.None : WindowDecorations.BorderOnly;
            EventHandler<ConfigChangedArgs> searchSettingsChanged = (_, args) =>
            {
                if (args.Name == nameof(KitopiaConfig.hideSearchWindowBorder))
                    Dispatcher.UIThread.Invoke(ApplyWindowBorder);
                else if (args.Name == nameof(KitopiaConfig.verticalEmptySearchResults))
                    Dispatcher.UIThread.Invoke(() => (DataContext as SearchWindowViewModel)?.LoadLast());
            };
            ApplyWindowBorder();
            config.ConfigChanged += searchSettingsChanged;
            Closed += (_, _) => config.ConfigChanged -= searchSettingsChanged;
        }
        _preferredMaxHeight = MaxHeight;
        WeakReferenceMessenger.Default.Register<string, string>(this, "SearchWindowClose",
            (_, _) => { Dispatcher.UIThread.Invoke(() => { IsVisible = false; }); });
        #if DEBUG
        Topmost = false;
        #endif
        tx.GotFocus += (_, e) =>
        {
            if (!ReferenceEquals(e.Source, tx)) return;
            _focusedSearchItem = null;
            (DataContext as SearchWindowViewModel)?.UpdateSelection(resetToDefault: true);
        };
        PinnedList.AddHandler(KeyDownEvent, SearchItems_OnKeyDown, RoutingStrategies.Tunnel);
        dataGrid.AddHandler(KeyDownEvent, SearchItems_OnKeyDown, RoutingStrategies.Tunnel);
        PinnedList.AddHandler(TextInputEvent, SearchItems_OnTextInput, RoutingStrategies.Tunnel);
        dataGrid.AddHandler(TextInputEvent, SearchItems_OnTextInput, RoutingStrategies.Tunnel);
        dataGrid.GotFocus += (_, e) =>
        {
            if (e.Source is ListBoxItem { DataContext: SearchViewItem item }) _focusedSearchItem = item;
        };
        dataGrid.GetObservable(ListBox.SelectedItemProperty).Subscribe(selected =>
        {
            if (selected is null || !ReferenceEquals(selected, _focusedSearchItem)) return;
            Dispatcher.UIThread.Post(() =>
            {
                var topLevel = TopLevel.GetTopLevel(dataGrid);
                if (dataGrid.IsEffectivelyVisible && topLevel is Window { IsActive: true }
                                                  && topLevel.FocusManager?.GetFocusedElement() is null && ReferenceEquals(dataGrid.SelectedItem, selected))
                    FocusItem(dataGrid, dataGrid.SelectedIndex);
            }, DispatcherPriority.Loaded);
        });
        FilePreviewSurface.CloseRequested += () =>
            (DataContext as SearchWindowViewModel)?.ClosePreviewMode();

        everythingControl.ItemActivated += (_, item) =>
        {
            (DataContext as SearchWindowViewModel)?.ActivateItem(item);
        };
        everythingControl.SortChanged += (_, sortOrder) =>
        {
            if (DataContext is SearchWindowViewModel model)
                model.EverythingSortOrder = sortOrder;
        };
        everythingControl.NavigateUpRequested += (_, _) =>
        {
            if (PinnedList.IsEffectivelyVisible && PinnedList.Items.Count > 0)
                FocusItem(PinnedList, PinnedList.Items.Count - 1);
            else
                tx.Focus();
        };
        everythingControl.NavigateDownRequested += (_, _) =>
        {
            if (PinnedList.IsEffectivelyVisible && PinnedList.Items.Count > 0)
                FocusItem(PinnedList, 0);
            else
                everythingControl.FocusItem();
        };
        everythingControl.KeyDownRedirected += (_, e) =>
        {
            tx.Focus();
            e.Handled = true;
            tx.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = KeyDownEvent,
                Key = e.Key,
                KeyModifiers = e.KeyModifiers,
                PhysicalKey = e.PhysicalKey,
                KeySymbol = e.KeySymbol
            });
        };
        everythingControl.TextInputRedirected += (_, e) =>
        {
            tx.Focus();
            e.Handled = true;
            tx.RaiseEvent(new TextInputEventArgs { RoutedEvent = TextInputEvent, Text = e.Text });
        };
#if WINDOWS
        everythingControl.AddHandler(ContextRequestedEvent, (_, e) =>
        {
            if (DataContext is not SearchWindowViewModel { IsDirectorySearch: true }) return;
            e.Handled = true;
            // A pointer request on empty space must not act on a previously selected result.
            var hasPosition = e.TryGetPosition(everythingControl, out var point);
            if (hasPosition && everythingControl.InputHitTest(point) is Visual visual &&
                visual.FindAncestorOfType<DataGridRow>() is null) return;
            if (everythingControl.SelectedItem is not { OnlyKey.Length: > 0 } item) return;
            var position = hasPosition ? everythingControl.PointToScreen(point) :
                everythingControl.PointToScreen(new Point(16, 40));
            _isShellOperationActive = true;
            try { ShellUtils.InvokeFileContextMenu(this, item.OnlyKey, position); }
            finally { _isShellOperationActive = false; }
        }, RoutingStrategies.Tunnel);
        everythingControl.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (DataContext is not SearchWindowViewModel { IsDirectorySearch: true } model) return;
            var verb = (e.Key, e.KeyModifiers) switch
            {
                (Key.C, KeyModifiers.Control) => "copy",
                (Key.X, KeyModifiers.Control) => "cut",
                (Key.V, KeyModifiers.Control) => "paste",
                (Key.Delete, KeyModifiers.None) => "delete",
                (Key.Enter, KeyModifiers.Alt) => "properties",
                _ => null
            };
            if (verb is null) return;
            e.Handled = true;
            var path = verb == "paste" ? model.DirectorySearchPath : everythingControl.SelectedItem?.OnlyKey;
            if (string.IsNullOrEmpty(path)) return;
            _isShellOperationActive = true;
            try { ShellUtils.InvokeFileContextMenu(this, path, verb: verb); }
            finally { _isShellOperationActive = false; }
        }, RoutingStrategies.Tunnel);
#endif


        SizeChanged += (_, _) =>
        {
            if (IsVisible) PositionWindow();
        };
        _heightReleaseTimer.Tick += (_, _) =>
        {
            _heightReleaseTimer.Stop();
            if (_observedViewModel is { IsSemanticSearchPending: true, IsEverythingMode: false } && IsVisible) return;
            ReleasePendingSemanticHeight();
        };
        DataContextChanged += (_, _) => ObserveViewModel(DataContext as SearchWindowViewModel);
        Closed += (_, _) => ObserveViewModel(null);
        this.GetObservable(IsVisibleProperty).Subscribe(visible =>
        {
            if (DataContext is SearchWindowViewModel model)
            {
                model.SetWindowVisible(visible);
                if (visible) _ = model.CheckEverythingAvailabilityAsync();
                else
                {
                    model.CancelEverythingAvailabilityCheck();
                    model.ClearPastedInputs();
                }
            }
            if (!visible)
            {
                ReleasePendingSemanticHeight();
                EverythingStatusIndicator.Flyout?.Hide();
            }
        });
        ObserveViewModel(DataContext as SearchWindowViewModel);
    }

    private void ObserveViewModel(SearchWindowViewModel? model)
    {
        if (ReferenceEquals(_observedViewModel, model)) return;
        if (_observedViewModel is not null) _observedViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _observedViewModel = model;
        if (_observedViewModel is not null)
        {
            _observedViewModel.PropertyChanged += OnViewModelPropertyChanged;
            if (_observedViewModel.IsSemanticSearchPending && !_observedViewModel.IsEverythingMode)
                HoldPendingSemanticHeight(restartReleaseTimer: false);
            else
                ReleasePendingSemanticHeight();
        }
        else
        {
            ReleasePendingSemanticHeight();
        }
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (sender is not SearchWindowViewModel model) return;
        switch (e.PropertyName)
        {
            case nameof(SearchWindowViewModel.IsEverythingMode):
                if (model.IsEverythingMode) ReleasePendingSemanticHeight();
                break;
            case nameof(SearchWindowViewModel.Search):
                if (!model.IsEverythingMode) HoldPendingSemanticHeight(restartReleaseTimer: true);
                break;
            case nameof(SearchWindowViewModel.IsSemanticSearchPending):
                if (model.IsSemanticSearchPending && !model.IsEverythingMode)
                    HoldPendingSemanticHeight(restartReleaseTimer: false);
                else if (!_heightReleaseTimer.IsEnabled)
                    ReleasePendingSemanticHeight();
                break;
        }
    }

    private void HoldPendingSemanticHeight(bool restartReleaseTimer)
    {
        if (!IsVisible || SearchWindowPanel.Bounds.Height <= 0) return;
        var targetHeight = Math.Min(MaxHeight, Math.Max(MinHeight, SearchWindowPanel.Bounds.Height));
        if (!_isHoldingPendingSemanticHeight || targetHeight > SearchWindowPanel.MinHeight)
        {
            _isHoldingPendingSemanticHeight = true;
            SearchWindowPanel.MinHeight = targetHeight;
        }

        if (restartReleaseTimer)
        {
            _heightReleaseTimer.Stop();
            _heightReleaseTimer.Start();
        }
        else
        {
            _heightReleaseTimer.Stop();
        }
    }

    private void ReleasePendingSemanticHeight()
    {
        _heightReleaseTimer.Stop();
        if (!_isHoldingPendingSemanticHeight) return;
        _isHoldingPendingSemanticHeight = false;
        SearchWindowPanel.ClearValue(MinHeightProperty);
    }

    public override void Show()
    {
        _directorySearchArea = null;
        if (DataContext is SearchWindowViewModel model)
        {
            if (model.IsDirectorySearch)
            {
                model.DirectorySearchPath = null;
                // An empty directory query still has a scope, but assigning the same text won't trigger ToSearch.
                if (model.Search == string.Empty) model.ToSearch(string.Empty);
                else model.Search = string.Empty;
                model.LoadLastImmediately();
            }
            else if (string.IsNullOrEmpty(model.Search))
            {
                model.LoadLastImmediately();
            }
            else
            {
                model.UpdateSelection(resetToDefault: true);
            }
        }
        _placementScreen = null;
        var windowTool = ServiceManager.Services?.GetService<IWindowTool>();
        windowTool?.MoveWindowToMouseScreenCenter(this);
        _placementScreen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
        if (_placementScreen is { } screen)
        {
            MaxHeight = Math.Min(_preferredMaxHeight, screen.WorkingArea.Height / screen.Scaling * 0.6);
            MinHeight = Math.Min(180, MaxHeight);
            MinWidth = MaxWidth = Width = Math.Min(960, screen.WorkingArea.Width / screen.Scaling * 0.9);
        }
        PositionWindow();
        base.Show();
        if (windowTool is not null && TryGetPlatformHandle() is { } handle)
            windowTool.SetForegroundWindow(handle.Handle);
        else Activate();
        tx.Focus();
        tx.SelectAll();
    }

    public void ShowDirectorySearch(string directory, string text, PixelRect explorerBounds)
    {
        _placementScreen = Screens.ScreenFromPoint(explorerBounds.Center) ?? Screens.Primary;
        if (_placementScreen is { } screen)
        {
            var area = explorerBounds.Intersect(screen.WorkingArea);
            if (area.Width <= 0 || area.Height <= 0) area = screen.WorkingArea;
            _directorySearchArea = area;
            MinHeight = 0;
            MaxHeight = Math.Max(1, Math.Min(540, area.Height / screen.Scaling - 32));
            MinWidth = 0;
            MaxWidth = Width = Math.Max(1, Math.Min(720, area.Width / screen.Scaling - 32));
        }
        if (DataContext is SearchWindowViewModel model)
        {
            model.ClearPastedInputs();
            model.NowInSelectMode = false;
            model.DirectorySearchPath = directory;
            if (model.Search == text) model.ToSearch(text);
            else model.Search = text;
        }
        PositionWindow();
        base.Show();
        if (ServiceManager.Services?.GetService<IWindowTool>() is { } windowTool && TryGetPlatformHandle() is { } handle)
            windowTool.SetForegroundWindow(handle.Handle);
        else Activate();
        tx.Focus();
        tx.CaretIndex = tx.Text?.Length ?? 0;
        tx.SelectionStart = tx.SelectionEnd = tx.CaretIndex;
    }

    private void PositionWindow()
    {
        if (_placementScreen is not { } screen) return;

        var size = Bounds.Size;
        if (size.Width <= 0 && Width > 0)
        {
            size = new Size(Width, size.Height > 0 ? size.Height : (MinHeight > 0 ? MinHeight : 180));
        }

        var newPosition = GetSearchWindowPosition(_directorySearchArea ?? screen.WorkingArea,
            screen.Scaling, size, _directorySearchArea.HasValue);
        if (Position != newPosition)
        {
            Position = newPosition;
        }
    }

    internal static PixelPoint GetSearchWindowPosition(PixelRect area, double scaling, Size size, bool bottomRight = false)
    {
        var width = (int)Math.Ceiling(size.Width * scaling);
        var height = (int)Math.Ceiling(size.Height * scaling);
        if (bottomRight)
        {
            var margin = (int)Math.Ceiling(16 * scaling);
            return new PixelPoint(Math.Max(area.X, area.Right - width - margin),
                Math.Max(area.Y, area.Bottom - height - margin));
        }
        return new PixelPoint(
            area.X + Math.Max(0, (area.Width - width) / 2),
            Math.Clamp(area.Y + area.Height / 4, area.Y, Math.Max(area.Y, area.Bottom - height)));
    }

    private void w_Deactivated(object? sender, EventArgs eventArgs)
    {
        // Native foreground activation can briefly deactivate the window before activating it again.
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsActive && !_isShellOperationActive) Hide();
        }, DispatcherPriority.Background);
    }


    private void w_Activated(object sender, EventArgs e)
    {
        if (_isShellOperationActive) return;
        Focus();
        tx.Focus();
    }

    private void OnPastingFromClipboard(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (DataContext is SearchWindowViewModel model && model.PasteClipboardInput())
                e.Handled = true;
        }
        catch (Exception exception)
        {
            LogManager.Logger.Warning(exception, "Could not paste search input");
        }
    }

    private void tx_BackspaceKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Back || e.KeyModifiers != KeyModifiers.None
            || !ReferenceEquals(FocusManager?.GetFocusedElement(), tx)
            || !string.IsNullOrEmpty(tx.Text) || DataContext is not SearchWindowViewModel searchModel
            || searchModel.PastedInputs.Count == 0) return;

        searchModel.RemoveLastPastedInputBatch();
        e.Handled = true;
    }

    private void tx_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            if (DataContext is SearchWindowViewModel viewModel)
            {
                if (viewModel.SelectedPinnedItem is { } pinnedItem)
                    viewModel.OpenFile(pinnedItem);
                else
                    viewModel.ActivateItem(viewModel.SelectedItem);
            }

            e.Handled = true;
        }
        else if (e.Key == Key.Down && e.KeyModifiers == KeyModifiers.None)
        {
            var advanceSelection = false;
            if (PinnedList.IsEffectivelyVisible && PinnedList.Items.Count > 0)
            {
                advanceSelection = PinnedList.SelectedIndex >= 0;
                FocusItem(PinnedList, Math.Max(0, PinnedList.SelectedIndex));
            }
            else if (DataContext is SearchWindowViewModel { IsEverythingMode: true })
            {
                advanceSelection = everythingControl.SelectedItem is not null;
                everythingControl.FocusItem(everythingControl.SelectedItem);
            }
            else if (dataGrid.Items.Count > 0)
            {
                advanceSelection = dataGrid.SelectedIndex >= 0;
                FocusItem(dataGrid, Math.Max(0, dataGrid.SelectedIndex));
            }
            e.Handled = true;
            if (advanceSelection && FocusManager?.GetFocusedElement() is InputElement target)
                target.RaiseEvent(new KeyEventArgs
                {
                    RoutedEvent = KeyDownEvent,
                    Key = e.Key,
                    KeyModifiers = e.KeyModifiers,
                    PhysicalKey = e.PhysicalKey,
                    KeySymbol = e.KeySymbol
                });
        }
    }

    private static void FocusItem(ListBox list, int index)
    {
        if (index < 0 || index >= list.Items.Count) return;

        list.SelectedIndex = index;
        list.ScrollIntoView(index);
        list.UpdateLayout();
        (list.ContainerFromIndex(index) ?? (Control)list).Focus(NavigationMethod.Directional);
    }

    private void SearchItems_OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is not ListBox list || (e.Source is not ListBoxItem && !ReferenceEquals(e.Source, list))) return;

        if (e.Key == Key.Enter)
        {
            if (DataContext is SearchWindowViewModel viewModel)
            {
                if (ReferenceEquals(list, PinnedList))
                    viewModel.OpenFile((SearchViewItem?)list.SelectedItem);
                else
                    viewModel.ActivateItem((SearchViewItem?)list.SelectedItem);
            }
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Apps || (e.Key == Key.F10 && e.KeyModifiers == KeyModifiers.Shift))
        {
            var button = list.ContainerFromIndex(list.SelectedIndex)?.GetVisualDescendants().OfType<Button>().FirstOrDefault();
            button?.ContextFlyout?.ShowAt(button);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Up && e.KeyModifiers == KeyModifiers.None)
        {
            if (ReferenceEquals(list, PinnedList))
            {
                if (list.SelectedIndex > 0)
                    FocusItem(list, list.SelectedIndex - 1);
                else
                    tx.Focus();
                e.Handled = true;
                return;
            }

            if (list.SelectedIndex <= 0)
            {
                if (ReferenceEquals(list, dataGrid) && PinnedList.IsEffectivelyVisible && PinnedList.Items.Count > 0)
                {
                    FocusItem(PinnedList, PinnedList.Items.Count - 1);
                }
                else
                    tx.Focus();
                e.Handled = true;
                return;
            }
        }

        if (e.Key == Key.Down && e.KeyModifiers == KeyModifiers.None)
        {
            if (ReferenceEquals(list, PinnedList))
            {
                if (list.SelectedIndex < list.Items.Count - 1)
                {
                    FocusItem(list, Math.Max(0, list.SelectedIndex + 1));
                }
                else if (DataContext is SearchWindowViewModel { IsEverythingMode: true, ItemsViewList.Count: > 0 })
                {
                    everythingControl.FocusItem();
                }
                else if (dataGrid.Items.Count > 0)
                {
                    FocusItem(dataGrid, 0);
                }
                else
                {
                    FocusItem(PinnedList, 0);
                }

                e.Handled = true;
                return;
            }

            if (ReferenceEquals(list, dataGrid) && list.SelectedIndex >= list.Items.Count - 1)
            {
                if (PinnedList.IsEffectivelyVisible && PinnedList.Items.Count > 0)
                    FocusItem(PinnedList, 0);
                else
                    FocusItem(dataGrid, 0);

                e.Handled = true;
                return;
            }
        }
        if (e.Key is Key.Up or Key.Down or Key.Left or Key.Right or Key.Home or Key.End or Key.Tab
            or Key.PageDown or Key.PageUp or Key.Escape or Key.LeftShift or Key.RightShift
            or Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin
            or >= Key.F1 and <= Key.F24) return;

        // The original event route still points at the list after focus changes.
        tx.Focus();
        e.Handled = true;
        tx.RaiseEvent(new KeyEventArgs
        {
            RoutedEvent = KeyDownEvent,
            Key = e.Key,
            KeyModifiers = e.KeyModifiers,
            PhysicalKey = e.PhysicalKey,
            KeySymbol = e.KeySymbol
        });
    }

    private void SearchItems_OnTextInput(object? sender, TextInputEventArgs e)
    {
        tx.Focus();
        e.Handled = true;
        tx.RaiseEvent(new TextInputEventArgs { RoutedEvent = TextInputEvent, Text = e.Text });
    }

    private void InputElement_OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;

        if (DataContext is SearchWindowViewModel { IsPreviewMode: true } viewModel)
        {
            viewModel.ClosePreviewMode();
            e.Handled = true;
            return;
        }

        IsVisible = false;
        e.Handled = true;
    }

    private void SearchItem_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(sender, e.Source) && sender is Button { DataContext: SearchViewItem item }
                                              && DataContext is SearchWindowViewModel viewModel)
        {
            viewModel.ClickItem(item);
        }
    }

    private void Window_OnClosing(object? sender, WindowClosingEventArgs e)
    {
        e.Cancel = true;
        IsVisible = false;
    }

    private void HorizonScroll(object? sender, PointerWheelEventArgs pointerWheelEventArgs)
    {
        var scrollViewer = sender as ScrollViewer
                           ?? (sender as ListBox)?.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        if (scrollViewer is not null)
        {
            // 获取滚轮滚动的增量值
            var delta = pointerWheelEventArgs.Delta.Y;

            // 调整滚动条的横向偏移
            scrollViewer.Offset = new Vector(scrollViewer.Offset.X - delta * 20, scrollViewer.Offset.Y);

            // 标记事件为已处理，防止默认的垂直滚动
            pointerWheelEventArgs.Handled = true;
        }
    }

    private void ToggleButton_OnIsCheckedChanged(object? sender, RoutedEventArgs e)
    {
        var viewModel = DataContext as SearchWindowViewModel;
        if (viewModel is not null)
        {
            Dispatcher.UIThread.Post(viewModel.UpdateFilter);
        }
    }
}
