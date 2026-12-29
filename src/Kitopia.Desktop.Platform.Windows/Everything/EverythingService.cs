using Kitopia.Desktop.Abstractions.Shell;
using Kitopia.Desktop.Features.Indexing;
using PluginCore.Notifications;
using Kitopia.Desktop.Features.Search;
using Kitopia.Desktop.Platform.Windows.AppTools;
using PluginCore;

namespace Kitopia.Desktop.Platform.Windows.Everything;

public sealed class EverythingService(IDesktopShell shell, INotificationService notifications) : IEverythingService
{
    public bool IsAvailable(CancellationToken cancellationToken = default) => EverythingClient.IsAvailable(cancellationToken);
    public void AutoStart(IIndexService index) => AppIndexer.AutoStartEverything(index, shell, notifications);
    public IEnumerable<string> EnumerateIndexedFiles() => EverythingClient.EnumerateIndexedFiles();
    public IReadOnlyList<SearchViewItem> Search(string query, int offset, int count,
        EverythingSortOrder sortOrder, CancellationToken cancellationToken) =>
        EverythingClient.Search(query, offset, count, sortOrder, cancellationToken);
}
