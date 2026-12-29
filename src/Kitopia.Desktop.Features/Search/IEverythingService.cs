using Kitopia.Desktop.Features.Indexing;
using PluginCore;

namespace Kitopia.Desktop.Features.Search;

/// <summary>Optional platform capability. A registered engine may still be temporarily unavailable.</summary>
public interface IEverythingService
{
    bool IsAvailable(CancellationToken cancellationToken = default);
    void AutoStart(IIndexService index);
    IEnumerable<string> EnumerateIndexedFiles();
    IReadOnlyList<SearchViewItem> Search(string query, int offset, int count,
        EverythingSortOrder sortOrder, CancellationToken cancellationToken);
}
