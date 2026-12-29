using System.ComponentModel;
using Avalonia.Controls.Notifications;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Kitopia.Desktop.Features.Indexing;
using Kitopia.Desktop.Features.Search.Semantic;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.Utils;
using Kitopia.Desktop.Features.Services.Plugin;
using Kitopia.Desktop.Features.ViewModel.Pages.plugin;
using Kitopia.Feature.Localization;
using PluginCore;
using PluginCore.Notifications;

namespace Kitopia.Desktop.Features.ViewModel.Pages;

public partial class IndexStatusPageViewModel : ObservableObject, IDisposable
{
    private readonly IIndexService _indexService;
    private readonly IIndexMaintenanceService _maintenanceService;
    private readonly INavigationService _navigationService;
    private readonly INotificationService _notifications;
    private readonly IWindowTool? _windowTool;
    private readonly IPromptService? _prompt;
    private IndexStatusSnapshot? _pendingStatus;
    private CancellationTokenSource? _operationCancellation;
    private string? _preparingOperation;
    private string? _operationError;
    private int _statusUpdateQueued;
    private bool _disposed;

    [ObservableProperty] private IndexStatusSnapshot _status;

    public IndexStatusPageViewModel(IIndexService indexService, IIndexMaintenanceService maintenanceService,
        INavigationService navigationService, INotificationService notifications,
        IWindowTool? windowTool = null, IPromptService? prompt = null)
    {
        _windowTool = windowTool;
        _prompt = prompt;
        _indexService = indexService;
        _maintenanceService = maintenanceService;
        _navigationService = navigationService;
        _notifications = notifications;
        Status = indexService.GetStatus();
        indexService.StatusChanged += OnIndexStatusChanged;
        Lang.Current.PropertyChanged += OnLanguageChanged;
        WeakReferenceMessenger.Default.Register<PluginsReloaded>(this, static (recipient, _) =>
            ((IndexStatusPageViewModel)recipient).OnPropertyChanged(nameof(SemanticModelMissing)));
    }

    public bool CanRefreshApplications => _maintenanceService.CanRefreshApplications;
    public bool IsIndexingActive => _operationCancellation is not null || Status.IsRebuilding;
    public PluginDependencyViewModel SemanticDependency { get; } = new(
        PluginReleaseRules.HostBundledSemanticSearchPluginNameSign, "[1.0.0,2.0.0)",
        "lang.kitopia.plugins.semantic_features", EmbeddingGemmaModelPackage.DisplayName);
    public bool SemanticModelMissing => !SemanticDependency.IsAvailable;

    private void OnLanguageChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(Lang.Language)) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed) return;
            OnPropertyChanged(nameof(FileProgressText));
            OnPropertyChanged(nameof(ActiveOperationText));
            OnPropertyChanged(nameof(CurrentItemText));
            OnPropertyChanged(nameof(LatestErrorText));
            OnPropertyChanged(nameof(IndexControlToolTip));
        });
    }

    public bool IsProgressIndeterminate => IsIndexingActive && Status.TotalFileItems == 0;

    public int ProgressMaximum => Math.Max(Status.TotalFileItems, 1);

    public int ProgressValue => Math.Clamp(Status.CompletedFileItems, 0, ProgressMaximum);

    public string FileProgressText => Status.TotalFileItems > 0
        ? Lang.Format("lang.kitopia.value_value_files_completed", Status.CompletedFileItems, Status.TotalFileItems)
        : IsIndexingActive ? Lang.Get("lang.kitopia.preparing_file_list") : Lang.Get("lang.kitopia.file_indexing_has_not_started");

    public string ActiveOperationText
    {
        get
        {
            var operation = _preparingOperation ?? Status.CurrentOperation ?? Lang.Get("lang.kitopia.indexing_idle");
            return Status.IsPaused ? Lang.Format("lang.kitopia.paused_value", Lang.Get(operation)) : Lang.Get(operation);
        }
    }

    public string CurrentItemText => string.IsNullOrWhiteSpace(Status.CurrentItem)
        ? IsIndexingActive ? Lang.Get("lang.kitopia.waiting_for_next_item") : Lang.Get("lang.kitopia.none")
        : Status.CurrentItem;

    public string LatestErrorText => Lang.Get(_operationError ?? Status.LastError ?? "lang.kitopia.none");

    public string IndexControlGlyph => Status.IsRebuilding && !Status.IsPaused ?  "\uf5a1": "\uedb5";

    public string IndexControlToolTip => Status.IsRebuilding
        ? Status.IsPaused ? Lang.Get("lang.kitopia.resume_indexing") : Lang.Get("lang.kitopia.pause_indexing")
        : Lang.Get("lang.kitopia.start_indexing");

    [RelayCommand]
    private void OpenEverythingSettings() => _navigationService.Navigate("settings/field/useEverythingForIndexing");

    [RelayCommand]
    private void OpenManagedIndexSettings() => _navigationService.Navigate("settings/field/managedIndexDirectories");

    [RelayCommand(CanExecute = nameof(CanRefreshApplications))]
    private async Task RefreshApplicationsAsync()
    {
        if (!CanRefreshApplications) return;
        if (RefreshApplicationsCommand.ExecutionTask is { IsCompleted: false } pending)
        {
            await pending;
            return;
        }

        try
        {
            await _maintenanceService.RefreshApplicationsAsync();
        }
        catch (Exception exception)
        {
            await _notifications.NotifyAsync(Lang.Get("lang.kitopia.refresh_application_index_failed"),
                exception.Message, PluginCore.Notifications.NotificationSeverity.Error);
        }
    }

    [RelayCommand(CanExecute = nameof(CanToggleIndexing))]
    private Task ToggleIndexingAsync()
    {
        if (!Status.IsRebuilding)
        {
            return RunIndexingAsync(rebuild: false);
        }

        if (Status.IsPaused)
        {
            _indexService.ResumeIndexing();
        }
        else
        {
            _indexService.PauseIndexing();
        }

        return Task.CompletedTask;
    }

    [RelayCommand(CanExecute = nameof(CanCancelIndexing))]
    private void CancelIndexing()
    {
        _operationCancellation?.Cancel();
        _indexService.CancelIndexing();
    }

    [RelayCommand(CanExecute = nameof(CanResetAndRebuild))]
    private void ConfirmResetAndRebuild()
    {
        var title = Lang.Get("lang.kitopia.reset_the_file_index");
        var body = Lang.Get("lang.kitopia.remove_the_index_embeddings_and_fingerprints_then_rescan_your_files_and_indexing_settings_will_be_kept");
        var confirmLabel = Lang.Get("lang.kitopia.reset_and_rebuild");
        var cancelLabel = Lang.Get("lang.kitopia.cancel");
        var foreground = _windowTool?.GetForegroundWindow();
        if (foreground is not null && _prompt is { } prompt)
        {
            _ = ConfirmResetAndRebuildAsync(prompt, foreground, title, body, confirmLabel, cancelLabel);
            return;
        }
        _ = _notifications.NotifyAsync(new PluginCore.Notifications.NotificationMessage
        {
            Title = title,
            Body = body,
            Severity = PluginCore.Notifications.NotificationSeverity.Warning,
            Duration = null,
            Actions =
            [
                new PluginCore.Notifications.NotificationAction
                {
                    Label = confirmLabel,
                    IsPrimary = true,
                    Callback = () => _ = RunIndexingAsync(rebuild: true, reset: true)
                },
                new PluginCore.Notifications.NotificationAction { Label = cancelLabel }
            ]
        });
    }

    private async Task ConfirmResetAndRebuildAsync(IPromptService prompt, Avalonia.Controls.Window owner,
        string title, string body, string confirmLabel, string cancelLabel)
    {
        if (await prompt.ConfirmAsync(owner, new ConfirmationRequest
            {
                Title = title,
                Body = body,
                ConfirmLabel = confirmLabel,
                CancelLabel = cancelLabel
            }))
        {
            await RunIndexingAsync(rebuild: true, reset: true);
        }
    }

    private bool CanToggleIndexing() => !IsIndexingActive || Status.IsRebuilding;

    private bool CanCancelIndexing() => IsIndexingActive;

    private bool CanResetAndRebuild() => _operationCancellation is null;

    [RelayCommand(CanExecute = nameof(CanResetAndRebuild))]
    private Task RebuildAsync() => RunIndexingAsync(rebuild: true);

    private async Task RunIndexingAsync(bool rebuild, bool reset = false)
    {
        if (_operationCancellation is not null)
        {
            return;
        }

        var cancellation = new CancellationTokenSource();
        _operationCancellation = cancellation;
        _operationError = null;
        SetPreparingOperation("lang.kitopia.stopping_background_indexing");
        NotifyOperationStateChanged();
        try
        {
            var token = cancellation.Token;
            _indexService.CancelIndexing();
            await _maintenanceService.StopBackgroundIndexingAsync();
            token.ThrowIfCancellationRequested();
            if (reset)
            {
                SetPreparingOperation("lang.kitopia.clearing_all_file_index");
                await _indexService.ResetAsync(token);
                token.ThrowIfCancellationRequested();
            }
            SetPreparingOperation("lang.kitopia.refreshing_file_sources");
            await _maintenanceService.RefreshManagedFilesAsync(token);
            await _maintenanceService.RefreshEverythingFilesAsync(token);
            token.ThrowIfCancellationRequested();
            SetPreparingOperation(rebuild ? "lang.kitopia.rebuilding_file_index" : "lang.kitopia.waiting_for_indexing_tasks");
            if (rebuild) await _indexService.RebuildAsync(IndexRebuildScope.All, token);
            else await _indexService.IndexIncrementalAsync(IndexRebuildScope.Files, token);
            token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            _operationError = "索引任务已取消";
        }
        catch (Exception exception)
        {
            _operationError = exception.Message;
            _ = _notifications.NotifyAsync(Lang.Get("lang.kitopia.indexing_failed"), exception.Message, PluginCore.Notifications.NotificationSeverity.Error);
        }
        finally
        {
            if (ReferenceEquals(_operationCancellation, cancellation))
            {
                _operationCancellation = null;
            }

            cancellation.Dispose();
            _preparingOperation = null;
            NotifyOperationStateChanged();
        }
    }

    private void OnIndexStatusChanged(object? sender, IndexStatusSnapshot _)
    {
        if (_disposed)
        {
            return;
        }

        // StatusChanged can be raised by the indexing loop and the asynchronous count
        // publisher concurrently. Always queue the service's newest snapshot so a late
        // notification cannot replace a newer progress value in the page.
        Volatile.Write(ref _pendingStatus, _indexService.GetStatus());
        if (Interlocked.Exchange(ref _statusUpdateQueued, 1) != 0)
        {
            return;
        }

        Dispatcher.UIThread.Post(ApplyPendingStatus);
    }

    private void ApplyPendingStatus()
    {
        if (_disposed)
        {
            Volatile.Write(ref _statusUpdateQueued, 0);
            return;
        }

        var appliedStatus = Volatile.Read(ref _pendingStatus);
        if (appliedStatus is not null)
        {
            Status = appliedStatus;
        }

        Volatile.Write(ref _statusUpdateQueued, 0);
        if (ReferenceEquals(appliedStatus, Volatile.Read(ref _pendingStatus))
            || Interlocked.Exchange(ref _statusUpdateQueued, 1) != 0)
        {
            return;
        }

        Dispatcher.UIThread.Post(ApplyPendingStatus);
    }

    partial void OnStatusChanged(IndexStatusSnapshot value) => NotifyOperationStateChanged();

    private void SetPreparingOperation(string operation)
    {
        _preparingOperation = operation;
        OnPropertyChanged(nameof(ActiveOperationText));
    }

    private void NotifyOperationStateChanged()
    {
        OnPropertyChanged(nameof(IsIndexingActive));
        OnPropertyChanged(nameof(IsProgressIndeterminate));
        OnPropertyChanged(nameof(ProgressMaximum));
        OnPropertyChanged(nameof(ProgressValue));
        OnPropertyChanged(nameof(FileProgressText));
        OnPropertyChanged(nameof(ActiveOperationText));
        OnPropertyChanged(nameof(CurrentItemText));
        OnPropertyChanged(nameof(LatestErrorText));
        OnPropertyChanged(nameof(SemanticModelMissing));
        OnPropertyChanged(nameof(IndexControlGlyph));
        OnPropertyChanged(nameof(IndexControlToolTip));
        ToggleIndexingCommand.NotifyCanExecuteChanged();
        CancelIndexingCommand.NotifyCanExecuteChanged();
        RebuildCommand.NotifyCanExecuteChanged();
        ConfirmResetAndRebuildCommand.NotifyCanExecuteChanged();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _indexService.StatusChanged -= OnIndexStatusChanged;
        Lang.Current.PropertyChanged -= OnLanguageChanged;
        WeakReferenceMessenger.Default.UnregisterAll(this);
        SemanticDependency.Dispose();
        _disposed = true;
    }
}
