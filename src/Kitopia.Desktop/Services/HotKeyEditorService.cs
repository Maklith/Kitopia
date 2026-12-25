using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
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

        var resolvedOwner = owner as Window ??
                            ((Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)
                                ?.MainWindow is { IsVisible: true } mainWindow
                                    ? mainWindow
                                    : null);

        var hotKeyEditor = new HotKeyEditorWindow(hotKeyModel) {
            WindowStartupLocation = resolvedOwner is not null
                ? WindowStartupLocation.CenterOwner
                : WindowStartupLocation.CenterScreen,
            Title = Lang.Get("lang.kitopia.edit_hotkey")
        };

        if (resolvedOwner is null)
            hotKeyEditor.Show();
        else
            hotKeyEditor.ShowDialog(resolvedOwner);
    }
}