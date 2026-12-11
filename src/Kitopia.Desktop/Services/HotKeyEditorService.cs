using Kitopia.Feature.Localization;
using Kitopia.Desktop.Features.Services.HotKey;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Windows;
using Window = Avalonia.Controls.Window;
using WindowStartupLocation = Avalonia.Controls.WindowStartupLocation;

namespace Kitopia.Desktop.Services;

public class HotKeyEditorService(IHotKetImpl hotKeyImpl) : IHotKeyEditor
{
    public void EditByUuid(string uuid, object? owner)
    {
        var hotKeyModel = hotKeyImpl.GetByUuid(uuid);
        if (hotKeyModel == null) return;

        var hotKeyEditor = new HotKeyEditorWindow(hotKeyModel) {
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Title = Lang.Get("lang.kitopia.edit_hotkey")
        };

        if (owner is null)
            hotKeyEditor.Show();
        else
            hotKeyEditor.ShowDialog((Window)owner);
    }
}