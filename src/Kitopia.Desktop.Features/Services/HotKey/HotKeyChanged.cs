namespace Kitopia.Desktop.Features.Services.HotKey;

public enum HotKeyChangeKind
{
    Added,
    Updated,
    Removed,
    StatusChanged
}

public enum HotKeyRegistrationState
{
    Disabled,
    Unset,
    Deferred,
    Active,
    Conflict,
    Failed
}

public enum HotKeyFailureReason
{
    None,
    DuplicateInApp,
    OccupiedBySystem,
    InvalidConfig,
    PlatformUnavailable
}

public sealed record HotKeyStatus(
    HotKeyRegistrationState State,
    HotKeyFailureReason FailureReason = HotKeyFailureReason.None,
    string? ConflictingUuid = null)
{
    public bool IsActive => State == HotKeyRegistrationState.Active;
    public bool HasConflict => State == HotKeyRegistrationState.Conflict;
    public bool NeedsAttention => State is HotKeyRegistrationState.Conflict or HotKeyRegistrationState.Failed;
}

public sealed record HotKeyChanged(string Uuid, HotKeyChangeKind Kind);
