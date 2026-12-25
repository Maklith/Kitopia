using System.Collections.ObjectModel;

namespace Kitopia.Desktop.Services;

internal sealed class NotificationHostViewModel
{
    public ObservableCollection<NotificationItemViewModel> Items { get; } = [];
}
