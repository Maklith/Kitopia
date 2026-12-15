using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Kitopia.Desktop.Features.Search.Preview;
using Kitopia.Desktop.Features.Services.Downloads;
using Kitopia.Feature.Downloads;

namespace Kitopia.Desktop.Features.ViewModel.Pages;

public sealed partial class DownloadTaskViewModel : ObservableObject
{
    private DownloadTask _task;
    private readonly Action _updateBulkCommands;
    private long _received;
    private long _total;
    private long _speed;

    internal DownloadTaskViewModel(DownloadTask task, Action updateBulkCommands)
    {
        _task = task;
        _updateBulkCommands = updateBulkCommands;
    }

    public Guid Id => _task.Id;
    public string FileName => _task.FileName;
    public string KindKey => _task.Kind switch
    {
        "client" => "lang.kitopia.download_kind_client",
        "plugin" => "lang.kitopia.download_kind_plugin",
        "scenario" => "lang.kitopia.search.type.scenario",
        _ => _task.Kind
    };

    [ObservableProperty] private string? _error;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusKey), nameof(CanPause), nameof(CanResume), nameof(CanCancel),
        nameof(IsProgressIndeterminate), nameof(ProgressValue), nameof(TransferText), nameof(IsCompleted))]
    private DownloadState _state;

    public string StatusKey => State switch
    {
        DownloadState.Queued => "lang.kitopia.download_status_queued",
        DownloadState.Downloading => "lang.kitopia.download_status_downloading",
        DownloadState.Paused => "lang.kitopia.download_status_paused",
        DownloadState.Verifying => "lang.kitopia.download_status_verifying",
        DownloadState.Completed => "lang.kitopia.download_status_verified",
        DownloadState.Failed => "lang.kitopia.download_status_failed",
        DownloadState.Canceled => "lang.kitopia.cancelled",
        _ => "lang.kitopia.download_status_unknown"
    };

    public bool IsCompleted => State == DownloadState.Completed;
    public bool CanPause => State == DownloadState.Downloading;
    public bool CanResume => State == DownloadState.Paused;
    public bool CanCancel => State is DownloadState.Queued or DownloadState.Downloading or
        DownloadState.Paused or DownloadState.Verifying;
    public bool IsProgressIndeterminate => State == DownloadState.Verifying || (CanPause && _total <= 0);
    public double ProgressValue => IsCompleted ? 100 : _total > 0 ? Math.Clamp(_received * 100d / _total, 0, 100) : 0;
    public string TransferText => _total <= 0 || IsCompleted
        ? FilePreviewLoader.FormatSize(IsCompleted && _total > 0 ? _total : _received)
        : $"{FilePreviewLoader.FormatSize(_received)} / {FilePreviewLoader.FormatSize(_total)}";
    public string Speed => FilePreviewLoader.FormatSize(_speed);

    internal void Update(DownloadTask task)
    {
        if (!ReferenceEquals(task, _task))
        {
            _task = task;
            OnPropertyChanged(nameof(FileName));
            OnPropertyChanged(nameof(KindKey));
        }
        var state = task.State;
        var received = task.Received;
        var total = task.Total;
        if (_received != received || _total != total)
        {
            _received = received;
            _total = total;
            OnPropertyChanged(nameof(ProgressValue));
            OnPropertyChanged(nameof(IsProgressIndeterminate));
            OnPropertyChanged(nameof(TransferText));
        }
        SetProperty(ref _speed, Math.Max(0, (long)task.BytesPerSecond), nameof(Speed));
        Error = task.Error;
        State = state;
    }

    partial void OnStateChanged(DownloadState value) => _updateBulkCommands();

    [RelayCommand]
    private void Pause()
    {
        _task.Pause();
        Update(_task);
    }

    [RelayCommand]
    private void Resume()
    {
        _task.Resume();
        Update(_task);
    }

    [RelayCommand]
    private void Cancel() => _task.Cancel();
}
