using PluginCore;

namespace Kitopia.Desktop.Features.Services.Interfaces;

public interface IQuickMenuService
{
    void Toggle(HotKeyModel? trigger = null);
    void EditLayout();
    bool OwnsWindow(nint handle);
}
