using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Avalonia;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Irihi.Avalonia.Shared.Contracts;
using Kitopia.Desktop.Features.Services;
using Kitopia.Desktop.Features.Services.Interfaces;
using PluginCore.Notifications;
using Serilog;

namespace Kitopia.Desktop.Controls;

public sealed class ModalPromptViewModel : ObservableObject, IDialogContext
{
    private static readonly ILogger Logger = LogManager.Logger.ForContext<ModalPromptViewModel>();
    private readonly Action<string>? _onSelectionConfirmed;
    private readonly bool? _showIcon;
    private string? _selectedOption;

    public event EventHandler<object?>? RequestClose;

    public ModalPromptViewModel(NoticeDialogRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        Title = request.Title;
        Body = request.Body;
        Severity = request.Severity;
        _showIcon = request.ShowIcon;
        CanLightDismiss = request.CanLightDismiss;
        Options = [];
        ConfirmSelectionCommand = new RelayCommand(ConfirmSelection);

        foreach (var action in request.Actions)
        {
            var snapshot = action;
            Actions.Add(new ModalPromptActionViewModel(snapshot.Label, snapshot.IsPrimary, () =>
            {
                try
                {
                    snapshot.Callback?.Invoke();
                }
                catch (Exception ex)
                {
                    Logger.Error(ex, "Modal prompt action failed: {Label}", snapshot.Label);
                }

                if (snapshot.DismissOnClick)
                {
                    Close();
                }
            }));
        }
    }

    public ModalPromptViewModel(SelectionPromptRequest request, Action<string> onConfirmed)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(onConfirmed);

        Title = request.Title;
        Body = request.Body;
        Severity = request.Severity;
        FieldLabel = request.FieldLabel;
        CanLightDismiss = request.CanLightDismiss;
        Options = request.Options;
        SelectedOption = request.InitialOption is { } initial && request.Options.Contains(initial)
            ? initial
            : request.Options.FirstOrDefault();
        SelectionConfirmLabel = request.ConfirmLabel;
        _onSelectionConfirmed = onConfirmed;
        ConfirmSelectionCommand = new RelayCommand(ConfirmSelection);

        if (!string.IsNullOrWhiteSpace(request.CancelLabel))
        {
            Actions.Add(new ModalPromptActionViewModel(request.CancelLabel, isPrimary: false, Close));
        }
    }

    public void Close()
    {
        RequestClose?.Invoke(this, null);
    }

    public string Title { get; }

    public string Body { get; }

    public NotificationSeverity Severity { get; }

    public bool HasTitle => !string.IsNullOrWhiteSpace(Title);

    public bool HasIcon => _showIcon ?? (Severity switch
    {
        NotificationSeverity.Warning => true,
        NotificationSeverity.Error => true,
        NotificationSeverity.Success => true,
        _ => Actions.Count == 0 && !HasSelectionOptions && HasTitle
    });

    public Thickness ContentMargin => HasTitle ? new Thickness(0, 12, 0, 0) : new Thickness(0);

    public bool CanLightDismiss { get; }

    public string? FieldLabel { get; }

    public bool HasFieldLabel => !string.IsNullOrWhiteSpace(FieldLabel);

    public IReadOnlyList<string> Options { get; }

    public string? SelectedOption
    {
        get => _selectedOption;
        set => SetProperty(ref _selectedOption, value);
    }

    public string? SelectionConfirmLabel { get; }

    public bool HasSelectionOptions => Options.Count > 0;

    public bool HasSelectionConfirmation => HasSelectionOptions &&
                                            !string.IsNullOrWhiteSpace(SelectionConfirmLabel) &&
                                            _onSelectionConfirmed is not null;

    public IRelayCommand ConfirmSelectionCommand { get; }

    public ObservableCollection<ModalPromptActionViewModel> Actions { get; } = [];

    public bool HasActions => Actions.Count > 0;

    public bool HasFooter => HasSelectionConfirmation || HasActions;

    public bool IsInfo => Severity == NotificationSeverity.Info;

    public bool IsSuccess => Severity == NotificationSeverity.Success;

    public bool IsWarning => Severity == NotificationSeverity.Warning;

    public bool IsError => Severity == NotificationSeverity.Error;

    private void ConfirmSelection()
    {
        if (SelectedOption is null)
        {
            return;
        }

        _onSelectionConfirmed?.Invoke(SelectedOption);
        Close();
    }
}

public sealed class ModalPromptActionViewModel(string label, bool isPrimary, Action execute)
{
    public string Label { get; } = label;

    public bool IsPrimary { get; } = isPrimary;

    public IRelayCommand Command { get; } = new RelayCommand(execute);
}
