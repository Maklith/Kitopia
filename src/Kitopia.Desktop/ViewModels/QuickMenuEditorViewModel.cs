using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Kitopia.Desktop.Features.QuickMenu;
using Kitopia.Desktop.Features.Services.Plugin;
using PluginCore;

namespace Kitopia.Desktop.ViewModels;

internal sealed partial class QuickMenuEditorViewModel : ObservableObject
{
    internal sealed record Scope(string ProcessName);

    public ObservableCollection<Scope> Scopes { get; } = [];
    public HotKeyModel HotKey { get; }
    public ObservableCollection<QuickMenuTile> OrderedActions { get; } = [];
    public IReadOnlyList<QuickMenuTile> AvailableActions { get; }
    internal QuickMenuLayout Draft { get; private set; }

    [ObservableProperty] private Scope? _selectedScope;
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(AddApplicationCommand))] private string? _applicationName;
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(AddActionCommand), nameof(ReplaceActionCommand))]
    private QuickMenuTile? _selectedAvailableAction;
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(ReplaceActionCommand), nameof(RemoveActionCommand),
        nameof(MoveUpCommand), nameof(MoveDownCommand))]
    private int _selectedIndex = -1;
    [ObservableProperty] private bool _isSaving;

    internal QuickMenuEditorViewModel(QuickMenuLayout layout, HotKeyModel hotKey, string? processName,
        IActionRegistry actionRegistry)
    {
        HotKey = hotKey;
        Draft = layout with
        {
            Applications = CanonicalizeApplications(layout.Applications)
        };
        AvailableActions = actionRegistry.GetActions(ActionSurface.QuickMenu)
            .Select(action => new QuickMenuTile(new QuickMenuAction(action.Definition.Id), action)).ToArray();
        foreach (var name in Draft.Applications.Keys.Order(StringComparer.OrdinalIgnoreCase))
            Scopes.Add(new Scope(name));
        if (!string.IsNullOrWhiteSpace(processName))
            SelectedScope = FindOrAddScope(processName);
        else
            SelectedScope = Scopes.FirstOrDefault();
    }

    partial void OnSelectedScopeChanged(Scope? value)
    {
        SelectedIndex = -1;
        OrderedActions.Clear();
        if (value is null) return;
        foreach (var action in Draft.GetApplicationActions(value.ProcessName))
            OrderedActions.Add(AvailableActions.FirstOrDefault(tile => tile.Action == action) ?? new QuickMenuTile(action, null));
    }

    private static Dictionary<string, QuickMenuAction[]> CanonicalizeApplications(
        Dictionary<string, QuickMenuAction[]> applications)
    {
        var canonical = new Dictionary<string, QuickMenuAction[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, actions) in applications)
        {
            var processName = HotKeyModel.NormalizeProcessName(name);
            if (processName.Length > 0) canonical.TryAdd(processName, actions);
        }
        return canonical;
    }

    private Scope FindOrAddScope(string name)
    {
        var normalName = HotKeyModel.NormalizeProcessName(name);
        var scope = Scopes.FirstOrDefault(scope => string.Equals(scope.ProcessName, normalName, StringComparison.OrdinalIgnoreCase));
        if (scope is not null) return scope;
        scope = new Scope(normalName.ToLowerInvariant());
        Scopes.Add(scope);
        return scope;
    }

    private bool CanAddApplication() => !string.IsNullOrWhiteSpace(ApplicationName) &&
        HotKeyModel.NormalizeProcessName(ApplicationName).Length > 0;

    [RelayCommand(CanExecute = nameof(CanAddApplication))]
    private void AddApplication()
    {
        SelectedScope = FindOrAddScope(ApplicationName!);
        ApplicationName = null;
    }

    private bool HasSelection() => SelectedIndex >= 0 && SelectedIndex < OrderedActions.Count;
    private bool CanAddAction() => SelectedAvailableAction is not null;
    private bool CanReplaceAction() => HasSelection() && CanAddAction();
    private bool CanMoveUp() => HasSelection() && SelectedIndex > 0;
    private bool CanMoveDown() => HasSelection() && SelectedIndex < OrderedActions.Count - 1;

    [RelayCommand(CanExecute = nameof(CanAddAction))]
    private void AddAction()
    {
        OrderedActions.Add(SelectedAvailableAction!);
        SelectedIndex = OrderedActions.Count - 1;
        UpdateDraft();
    }

    [RelayCommand(CanExecute = nameof(CanReplaceAction))]
    private void ReplaceAction()
    {
        var index = SelectedIndex;
        if (OrderedActions[index] == SelectedAvailableAction) return;
        OrderedActions[index] = SelectedAvailableAction!;
        SelectedIndex = index;
        UpdateDraft();
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void RemoveAction()
    {
        var index = SelectedIndex;
        OrderedActions.RemoveAt(index);
        SelectedIndex = Math.Min(index, OrderedActions.Count - 1);
        UpdateDraft();
    }

    [RelayCommand(CanExecute = nameof(CanMoveUp))]
    private void MoveUp() => MoveAction(SelectedIndex - 1);

    [RelayCommand(CanExecute = nameof(CanMoveDown))]
    private void MoveDown() => MoveAction(SelectedIndex + 1);

    private void MoveAction(int destination)
    {
        OrderedActions.Move(SelectedIndex, destination);
        SelectedIndex = destination;
        UpdateDraft();
    }

    private void UpdateDraft()
    {
        var name = SelectedScope?.ProcessName;
        if (name is not null)
        {
            var actions = OrderedActions.Select(tile => tile.Action).ToArray();
            if (actions.Length == 0)
                Draft.Applications.Remove(name);
            else
                Draft.Applications[name] = actions;
        }

        MoveUpCommand.NotifyCanExecuteChanged();
        MoveDownCommand.NotifyCanExecuteChanged();
    }
}
