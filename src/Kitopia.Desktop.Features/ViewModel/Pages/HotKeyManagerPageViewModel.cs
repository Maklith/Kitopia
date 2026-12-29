using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Messaging;
using Kitopia.Desktop.Features.Services.HotKey;
using Kitopia.Desktop.Features.Services.Interfaces;
using PluginCore;

namespace Kitopia.Desktop.Features.ViewModel.Pages;

public partial class HotKeyManagerPageViewModel : ObservableObject
{
    private readonly IHotKetImpl? _hotkeys;
    public bool IsSupported => _hotkeys is not null;
    public ObservableCollection<HotKeyModel> KeyModels { get; }

    public HotKeyManagerPageViewModel(IHotKetImpl? hotkeys = null)
    {
        _hotkeys = hotkeys;
        KeyModels = hotkeys is null ? [] : new ObservableCollection<HotKeyModel>(hotkeys.GetAllRegistered());
        if (hotkeys is null) return;
        WeakReferenceMessenger.Default.Register<HotKeyChanged>(this, static (recipient, message) =>
        {
            var viewModel = (HotKeyManagerPageViewModel)recipient;
            if (Dispatcher.UIThread.CheckAccess()) viewModel.UpdateHotKey(message);
            else Dispatcher.UIThread.Post(() => viewModel.UpdateHotKey(message));
        });
    }

    private void UpdateHotKey(HotKeyChanged message)
    {
        var existing = KeyModels.FirstOrDefault(model => model.UUID == message.Uuid);
        var current = _hotkeys?.GetByUuid(message.Uuid);
        if (current is null)
        {
            if (existing is not null) KeyModels.Remove(existing);
        }
        else if (existing is null)
            KeyModels.Add(current);
        else if (!ReferenceEquals(existing, current))
            KeyModels[KeyModels.IndexOf(existing)] = current;
    }
}
