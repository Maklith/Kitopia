using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Kitopia.Desktop.Features.Services.Interfaces;

namespace Kitopia.Desktop.Features.ViewModel.Main;

/// <summary>
/// 应用程序视图模型 / Application view model for global app operations
/// </summary>
public partial class AppViewModel(IDesktopLifetime lifetime, INavigationService navigation, INotificationInbox inbox)
    : ObservableObject
{
    [RelayCommand]
    public Task Exit() => lifetime.ExitAsync();

    [RelayCommand]
    public void OpenMainWindow()
    {
        if (inbox.HasUnread)
        {
            var popupShown = inbox.ToggleInboxWindow();
            if (popupShown)
            {
                return;
            }

            navigation.Navigate("device/chat");
            inbox.ClearUnread();
        }

        navigation.Open("window/main");
    }
}
