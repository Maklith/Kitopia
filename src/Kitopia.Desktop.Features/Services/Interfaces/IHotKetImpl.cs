using PluginCore;

namespace Kitopia.Desktop.Features.Services.Interfaces;

public interface IHotKetImpl
{
    public void Init();
    public void StartHook();
    public bool Register(HotKeyModel hotKeyModel, Action<HotKeyModel> rallBack, bool initHotKey = true);
    public bool RegisterDeferred(HotKeyModel hotKeyModel, Action<HotKeyModel> callback) =>
        Register(hotKeyModel, callback, initHotKey: false);
    public bool CheckAvailability(HotKeyModel hotKeyModel) => true;
    public bool HasConflict(string uuid) => false;
    public IReadOnlyList<HotKeyModel> ActivateDeferred() => [];
    public bool UnRegister(string uuid);
    public bool Remove(string uuid);
    public bool RequestUserModify(string uuid);
    public bool Modify(HotKeyModel hotKeyModel);
    public HotKeyModel? GetByUuid(string uuid);

    public bool IsActive(string uuid);
    public IEnumerable<HotKeyModel> GetAllRegistered();

    public IEnumerable<HotKeyModel> AllRegistered => GetAllRegistered();
}