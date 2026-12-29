using Avalonia;
using CommunityToolkit.Mvvm.ComponentModel;
using Kitopia.Desktop.Features.Indexing;
using Kitopia.Feature.Localization;
using PluginCore.CustomScenario;

namespace Kitopia.Desktop.Features.CustomScenario.ViewModels.TaskEditor;

public sealed partial class NodeSearchGroup(string name, NodeSearchItemViewModel[] items) : ObservableObject
{
    public string Name { get; } = name;
    public NodeSearchItemViewModel[] Items { get; } = items;
    [ObservableProperty] private bool _expanded;
}

public sealed partial class TaskNodeSearchViewModel : ObservableObject
{
    private readonly ConnectorItem? _source;
    private readonly TaskEditorViewModel _editor;
    private readonly Point _location;
    private readonly NodeSearchItemViewModel[] _nodes;
    private readonly List<NodeSearchGroup> _groups = [];
    private IndexService.PinyinSearchItem<NodeSearchItemViewModel>[]? _pinyin;
    private string? _searchLanguage;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(Context))] private string _searchText = string.Empty;
    [ObservableProperty] private IReadOnlyList<object> _rows = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SelectedNode))] private object? _selectedRow;
    public NodeSearchItemViewModel? SelectedNode => SelectedRow as NodeSearchItemViewModel;
    public IReadOnlyList<NodeSearchItemViewModel> FilteredNodes { get; private set; } = [];
    public Action? CloseAction { get; set; }
    private readonly string _context;
    public string Context => ScenarioNodePresentation.IsSelectionQuery(SearchText)
        ? Lang.Get("lang.kitopia.nodes.selection_hint") : _context;

    public TaskNodeSearchViewModel(ConnectorItem? sourceConnector, TaskEditorViewModel editorViewModel, Point location)
    {
        _source = sourceConnector;
        _editor = editorViewModel;
        _location = location;
        _context = _source is null ? Lang.Get("lang.kitopia.editor.library") : Lang.Format(_source.ConnectorType switch
        {
            ConnectorType.Input => "lang.kitopia.editor.provide",
            ConnectorType.Output => "lang.kitopia.editor.consume",
            _ => "lang.kitopia.editor.connect"
        }, Lang.Get(_source.Title ?? ""), NodeSearchItemViewModel.TypeName(_source));

        var used = _editor.Graph.Nodes.OfType<ScenarioMethodNode>().Select(Key).ToHashSet();
        var recent = _editor.RecentNodeKeys;
        var flow = _source?.InputObject.SerializeType == typeof(NodeConnectorClass);
        var candidates = _editor.ScenarioMethodCategoryGroup.Childrens.SelectMany(group =>
            group.Value.Methods.Values.Select(node => new NodeSearchItemViewModel(node,
                Lang.Get(group.Value.DisplayName ?? group.Value.Name ?? group.Key), _source, _editor)))
            .Where(item => _source is null || item.Port != null)
            .Select(item =>
            {
                var key = Key(item.Node);
                var index = recent.IndexOf(key);
                return (Item: item, Used: used.Contains(key), Recent: index < 0 ? int.MaxValue : index, Key: key);
            });
        var ranked = candidates.OrderBy(c => c.Item.Legacy).ThenBy(c => c.Item.MatchRank)
            .ThenBy(c => flow ? c.Recent : 0).ThenByDescending(c => c.Used)
            .ThenByDescending(c => c.Item.Primary).ThenBy(c => c.Recent)
            .ThenBy(c => c.Item.Category, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(c => c.Item.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(c => c.Key, StringComparer.Ordinal).ToArray();
        _nodes = ranked.Select(c => c.Item).ToArray();
        var count = ranked.Take(5).TakeWhile(c => !c.Item.Legacy &&
            (_source != null && !flow || c.Used || c.Recent != int.MaxValue)).Count();
        if (count > 0)
            _groups.Add(new NodeSearchGroup(Lang.Get("lang.kitopia.editor.recommended"), _nodes[..count]) { Expanded = true });
        foreach (var group in _nodes.Skip(count).GroupBy(item => item.Category))
            _groups.Add(new NodeSearchGroup(group.Key, group.ToArray()));
        FilterNodes();
    }

    private static string Key(ScenarioMethodNode node)
    {
        var method = node.ScenarioMethod;
        return $"{method?.Type}/{method?.PluginInfo}/{method?.MethodId ?? method?.ValueName ?? method?.Method?.ToString() ?? node.Title}";
    }

    partial void OnSearchTextChanged(string value) => FilterNodes();

    private void FilterNodes()
    {
        var query = SearchText?.Trim();
        if (string.IsNullOrEmpty(query))
        {
            FilteredNodes = _nodes;
            ShowGroups();
            SelectedRow = Rows.OfType<NodeSearchItemViewModel>().FirstOrDefault() ?? Rows.FirstOrDefault();
            return;
        }

        if (ScenarioNodePresentation.IsSelectionQuery(query))
        {
            // The Explorer selection is an entry output, not a runtime file picker.
            FilteredNodes = _nodes.Where(item => item.Node.Input.Any(port => !port.OnlySelfInput &&
                ScenarioNodePresentation.ListKind(port) is "paths" or "textOrPaths")).ToArray();
            Rows = FilteredNodes;
            SelectedRow = Rows.FirstOrDefault();
            return;
        }

        if (_pinyin is null || _searchLanguage != Lang.Current.Language)
        {
            _pinyin = IndexService.CreatePinyinSearchItems(_nodes, item => item.DisplayName);
            _searchLanguage = Lang.Current.Language;
        }
        var pinyin = IndexService.SearchPinyinItems(_pinyin, query).ToHashSet();
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        int Relevance(NodeSearchItemViewModel item)
        {
            var method = item.Node.ScenarioMethod;
            if (method?.MethodId?.Equals(query, comparison) == true ||
                method?.Type == ScenarioMethodType.Action && query.Equals(method.ValueName, comparison)) return -1;
            var title = item.DisplayName;
            if (item.Aliases.Contains(query, StringComparer.OrdinalIgnoreCase)) return 0;
            if (title.Equals(query, comparison)) return 1;
            if (title.StartsWith(query, comparison)) return 2;
            if (title.Contains(query, comparison)) return 3;
            if (item.Aliases.Any(alias => alias.Contains(query, comparison))) return 4;
            if (pinyin.Contains(item)) return 5;
            return item.Category.Contains(query, comparison) || item.Detail.Contains(query, comparison) ||
                method?.Method?.Name.Contains(query, comparison) == true || method?.MethodId?.Contains(query, comparison) == true ? 6 : int.MaxValue;
        }
        FilteredNodes = _nodes.Select(item => (Item: item, Rank: Relevance(item))).Where(c => c.Rank != int.MaxValue)
            .OrderBy(c => c.Rank == -1 ? -1 : c.Item.Legacy ? 7 : c.Rank)
            .ThenBy(c => c.Item.OpensTool).ThenBy(c => c.Item.Node.ScenarioMethod?.MethodId == "path.copy-many")
            .Select(c => c.Item).ToArray();
        Rows = FilteredNodes;
        SelectedRow = Rows.FirstOrDefault();
    }

    private void ShowGroups()
    {
        var rows = new List<object>();
        foreach (var group in _groups)
        {
            rows.Add(group);
            if (group.Expanded) rows.AddRange(group.Items);
        }
        Rows = rows;
    }

    public void ActivateSelection()
    {
        if (SelectedRow is NodeSearchGroup group)
        {
            group.Expanded = !group.Expanded;
            ShowGroups();
            SelectedRow = group;
        }
        else ConfirmSelect(SelectedNode);
    }

    public void ConfirmSelect(NodeSearchItemViewModel? item)
    {
        item ??= SelectedNode;
        if (item is null) return;
        var node = (ScenarioMethodNode)item.Node.Copy();
        node.Location = _location;
        ConnectorItem? target = null;
        if (_source != null)
        {
            if (item.Port is not { } port) return;
            var index = item.Node.Input.IndexOf(port);
            target = index >= 0 ? node.Input[index] : node.Output[item.Node.Output.IndexOf(port)];
            if (!ScenarioGraph.CanConnect(_source, target)) return;
            if (target.IsAdvanced) node.ShowAdvanced = true;
        }
        _editor.Graph.Nodes.Add(node);
        _editor.IsModified = true;
        if (_source != null && target != null) _editor.Connect(_source, target);
        var recent = _editor.RecentNodeKeys;
        var key = Key(node);
        recent.Remove(key);
        recent.Insert(0, key);
        if (recent.Count > 5) recent.RemoveAt(5);
        CloseAction?.Invoke();
    }
}
