using Kitopia.Desktop.Features.Services.HotKey;
using PluginCore;

namespace Kitopia.Desktop.Features.Services.Interfaces;

public enum HotKeyEditResult
{
    Success,
    RegistrationFailed,
    SaveFailed
}

public interface IHotKetImpl
{
    public void Init();
    public void StartHook();
    public bool Register(HotKeyModel hotKeyModel, Action<HotKeyModel> rallBack, bool initHotKey = true);
    public bool RegisterDeferred(HotKeyModel hotKeyModel, Action<HotKeyModel> callback) =>
        Register(hotKeyModel, callback, initHotKey: false);
    public bool CheckAvailability(HotKeyModel hotKeyModel) => true;
    public bool HasConflict(string uuid) => false;
    public HotKeyStatus GetStatus(string uuid) =>
        HasConflict(uuid)
            ? new HotKeyStatus(HotKeyRegistrationState.Conflict, HotKeyFailureReason.OccupiedBySystem)
            : IsActive(uuid)
                ? new HotKeyStatus(HotKeyRegistrationState.Active)
                : GetByUuid(uuid) is { IsEnabled: true }
                    ? new HotKeyStatus(HotKeyRegistrationState.Unset)
                    : new HotKeyStatus(HotKeyRegistrationState.Disabled);
    public bool Retry(string uuid) => GetByUuid(uuid) is { } model && Modify(model);
    public IReadOnlyList<HotKeyModel> GetAttentionHotKeys() =>
        GetAllRegistered().Where(model => GetStatus(model.UUID).NeedsAttention).ToArray();
    public IReadOnlyList<HotKeyModel> ActivateDeferred() => [];
    public bool UnRegister(string uuid);
    public HotKeyEditResult UnRegisterWithResult(string uuid) =>
        UnRegister(uuid) ? HotKeyEditResult.Success : HotKeyEditResult.RegistrationFailed;
    public bool Remove(string uuid);
    public bool RequestUserModify(string uuid);
    public bool RequestUserModify(string uuid, string? initialValidationMessage, bool enableOnSave = false) =>
        RequestUserModify(uuid);
    public bool Modify(HotKeyModel hotKeyModel);
    public HotKeyEditResult ModifyWithResult(HotKeyModel hotKeyModel) =>
        Modify(hotKeyModel) ? HotKeyEditResult.Success : HotKeyEditResult.RegistrationFailed;
    public HotKeyModel? GetByUuid(string uuid);

    public bool IsActive(string uuid);
    public IEnumerable<HotKeyModel> GetAllRegistered();

    public IEnumerable<HotKeyModel> AllRegistered => GetAllRegistered();
}