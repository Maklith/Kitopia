using Avalonia.Controls;
using PluginCore.Notifications;

namespace Kitopia.Desktop.Features.Services.Interfaces;

public sealed record ConfirmationRequest
{
    public required string Title { get; init; }

    public required string Body { get; init; }

    public required string ConfirmLabel { get; init; }

    public required string CancelLabel { get; init; }

    public NotificationSeverity Severity { get; init; } = NotificationSeverity.Warning;

    public bool CanLightDismiss { get; init; } = true;
}

public sealed record SelectionPromptRequest
{
    public required string Title { get; init; }

    public required string Body { get; init; }

    public string? FieldLabel { get; init; }

    public required IReadOnlyList<string> Options { get; init; }

    public string? InitialOption { get; init; }

    public required string ConfirmLabel { get; init; }

    public string? CancelLabel { get; init; }

    public NotificationSeverity Severity { get; init; } = NotificationSeverity.Info;

    public bool CanLightDismiss { get; init; } = true;
}

public sealed record NoticeDialogRequest
{
    public required string Title { get; init; }

    public required string Body { get; init; }

    public NotificationSeverity Severity { get; init; } = NotificationSeverity.Info;

    public bool? ShowIcon { get; init; }

    public bool CanLightDismiss { get; init; } = true;

    public IReadOnlyList<NotificationAction> Actions { get; init; } = [];
}

/// <summary>
/// Modal confirmation, selection, and blocking dialog service (L4).
/// </summary>
public interface IPromptService
{
    Task<bool> ConfirmAsync(Window owner, ConfirmationRequest request,
        CancellationToken cancellationToken = default);

    Task<string?> SelectOptionAsync(Window owner, SelectionPromptRequest request,
        CancellationToken cancellationToken = default);

    Task ShowDialogAsync(Window owner, NoticeDialogRequest request,
        CancellationToken cancellationToken = default);
}
