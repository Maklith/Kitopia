using System;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PluginCore.Notifications;

namespace Kitopia.Desktop.Services;

internal sealed partial class NotificationItemViewModel : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTitle))]
    private string _title;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBody))]
    private string _body;

    private NotificationSeverity _severity;
    [ObservableProperty] private bool _isClosing;
    [ObservableProperty] private bool _showProgress;
    [ObservableProperty] private bool _isIndeterminate;
    [ObservableProperty] private double? _progressPercent;
    [ObservableProperty] private bool _isDismissible;

    public NotificationItemViewModel(Guid id, NotificationMessage message, Action dismissAction,
        Action? clickAction = null, bool showProgress = false, double? progressPercent = null,
        bool isIndeterminate = false)
    {
        ArgumentNullException.ThrowIfNull(message);

        Id = id;
        _title = message.Title;
        _body = message.Body;
        _severity = message.Severity;
        _isDismissible = message.IsDismissible;
        _showProgress = showProgress;
        _progressPercent = progressPercent;
        _isIndeterminate = isIndeterminate;
        OnDismiss = message.OnDismiss;
        DismissCommand = new RelayCommand(dismissAction);
        ClickCommand = clickAction is null ? null : new RelayCommand(clickAction);
        Actions.CollectionChanged += OnActionsCollectionChanged;
    }

    public Guid Id { get; }

    public bool IsTerminal { get; set; }

    public Action? OnDismiss { get; }

    public DateTimeOffset CreatedAt { get; } = DateTimeOffset.UtcNow;

    public string CreatedAtText => CreatedAt.ToLocalTime().ToString("HH:mm:ss");

    public ObservableCollection<NotificationActionViewModel> Actions { get; } = [];

    public bool HasTitle => !string.IsNullOrWhiteSpace(Title);

    public bool HasBody => !string.IsNullOrWhiteSpace(Body);

    public bool HasActions => Actions.Count > 0;

    public IRelayCommand DismissCommand { get; }

    public IRelayCommand? ClickCommand { get; }

    public NotificationSeverity Severity
    {
        get => _severity;
        set
        {
            if (!SetProperty(ref _severity, value))
            {
                return;
            }

            OnPropertyChanged(nameof(IsInfo));
            OnPropertyChanged(nameof(IsSuccess));
            OnPropertyChanged(nameof(IsWarning));
            OnPropertyChanged(nameof(IsError));
        }
    }

    public bool IsInfo => Severity == NotificationSeverity.Info;

    public bool IsSuccess => Severity == NotificationSeverity.Success;

    public bool IsWarning => Severity == NotificationSeverity.Warning;

    public bool IsError => Severity == NotificationSeverity.Error;

    private void OnActionsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(HasActions));
    }
}
