namespace Kitopia.Desktop.Features.Services.Interfaces;

public interface INotificationInbox
{
    bool HasUnread { get; }

    bool OpenLatestUnread();

    bool ToggleInboxWindow();

    void ClearUnread();
}
