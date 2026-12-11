using System.Collections.Generic;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Kitopia.Desktop.Features.QuickMenu;
using Kitopia.Feature.Localization;
using PluginCore;

namespace Kitopia.Desktop.ViewModels;

internal sealed partial class QuickMenuSectionViewModel : ObservableObject
{
    private const int PageSize = 4;
    private readonly IReadOnlyList<QuickMenuAction> _actions;
    private readonly bool _hasSelectedFiles;
    private readonly IActionRegistry _actionRegistry;
    private int _pageIndex;

    internal QuickMenuSectionViewModel(string processName, IReadOnlyList<QuickMenuAction> actions,
        bool hasSelectedFiles, IActionRegistry actionRegistry)
    {
        ProcessName = processName;
        _actions = actions.Where(action => actionRegistry.Find(action.ActionId) is not { } registered ||
                                            (registered.Definition.Surfaces & ActionSurface.QuickMenu) != 0).ToArray();
        _hasSelectedFiles = hasSelectedFiles;
        _actionRegistry = actionRegistry;
        RefreshTiles();
    }

    public string ProcessName { get; }
    public bool IsEmpty => _actions.Count == 0;
    public bool HasPages => PageCount > 1;
    public string PageLabel => Lang.Format("lang.kitopia.quick_menu.page", _pageIndex + 1, PageCount);
    private int PageCount => (_actions.Count + PageSize - 1) / PageSize;

    [ObservableProperty] private IReadOnlyList<QuickMenuTile> _tiles = [];

    [RelayCommand]
    private void PreviousPage() => TurnPage(-1);

    [RelayCommand]
    private void NextPage() => TurnPage(1);

    internal bool TurnPage(int direction)
    {
        if (!HasPages) return false;
        _pageIndex = (_pageIndex + direction + PageCount) % PageCount;
        RefreshTiles();
        OnPropertyChanged(nameof(PageLabel));
        return true;
    }

    private void RefreshTiles()
    {
        Tiles = _actions.Skip(_pageIndex * PageSize).Take(PageSize)
            .Select(action => new QuickMenuTile(action, _actionRegistry.Find(action.ActionId), _hasSelectedFiles))
            .ToArray();
    }
}
