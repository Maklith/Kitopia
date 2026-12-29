using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Kitopia.Desktop.Features.Services.Plugin;
using PluginCore;

namespace Kitopia.Desktop.Features.ViewModel.Pages;

public partial class HomePageViewModel : ObservableRecipient
{
    private static readonly IReadOnlyDictionary<string, int> CategoryOrders = new Dictionary<string, int>
    {
        ["lang.kitopia.search_and_windows"] = 0,
        ["lang.kitopia.screenshots_and_images"] = 1,
        ["lang.kitopia.files_and_devices"] = 2,
        ["lang.kitopia.automation_and_management"] = 3
    };

    private readonly IActionRegistry _actions;

    public ObservableCollection<ActionCategory> ActionCategories { get; } = [];

    public HomePageViewModel(IActionRegistry actions)
    {
        _actions = actions;
        _actions.ActionsChanged += OnActionsChanged;
        RefreshActions();
    }

    [RelayCommand]
    private async Task ExecuteActionAsync(IAction? action)
    {
        if (action is not null)
            await _actions.ExecuteAsync(action.Definition.Id, new ActionContext(ActionOrigin.Home));
    }

    private void OnActionsChanged(object? sender, EventArgs eventArgs)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            RefreshActions();
            return;
        }

        Dispatcher.UIThread.Post(RefreshActions);
    }

    private void RefreshActions()
    {
        var context = new ActionContext(ActionOrigin.Home);
        var categories = _actions.GetActions(ActionSurface.Home)
            // Dynamic availability (for example a running scenario) can change without ActionsChanged.
            .Where(action => action is not KitopiaActions.BuiltInAction builtIn || builtIn.SupportsPlatform(context))
            .GroupBy(action => action.Definition.Category)
            .OrderBy(group => CategoryOrders.GetValueOrDefault(group.Key, int.MaxValue))
            .ThenBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => new ActionCategory
            {
                Name = group.Key,
                Actions = group
                    .OrderBy(action => action.Definition.Order)
                    .ThenBy(action => action.Definition.Name, StringComparer.Ordinal)
                    .ToList()
            })
            .ToList();

        ActionCategories.Clear();
        foreach (var category in categories)
        {
            ActionCategories.Add(category);
        }
    }
}
