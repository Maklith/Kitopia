using System.Collections.ObjectModel;
using Avalonia;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Kitopia.Desktop.Features.Indexing;
using Kitopia.Feature.Localization;

namespace Kitopia.Desktop.Features.CustomScenario.ViewModels.TaskEditor;

public class NodeSearchItemViewModel
{
    public ScenarioMethodNode Node { get; }
    public string Title => Node.Title;
    public string? Detail { get; set; }

    public NodeSearchItemViewModel(ScenarioMethodNode node)
    {
        Node = node;
    }
}

public partial class TaskNodeSearchViewModel : ObservableObject
{
    private readonly ConnectorItem? _sourceConnector;
    private readonly TaskEditorViewModel _editorViewModel;
    private readonly Point _location;
    private readonly List<ScenarioMethodNode> _allCompatibleNodes = new();
    private IndexService.PinyinSearchItem<ScenarioMethodNode>[]? _pinyinSearchItems;
    private string? _searchLanguage;

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private ObservableCollection<NodeSearchItemViewModel> _filteredNodes = new();

    [ObservableProperty]
    private NodeSearchItemViewModel? _selectedNode;
    
    // Action to close the window
    public Action? CloseAction { get; set; }

    public TaskNodeSearchViewModel(ConnectorItem? sourceConnector, TaskEditorViewModel editorViewModel, Point location)
    {
        _sourceConnector = sourceConnector;
        _editorViewModel = editorViewModel;
        _location = location;

        LoadCompatibleNodes();
        
        // Setup search throttling
        PropertyChanged += (s, e) =>
        {
            if (e.PropertyName == nameof(SearchText))
            {
                FilterNodes();
            }
        };
    }

    private void LoadCompatibleNodes()
    {
        var rootGroup = _editorViewModel.ScenarioMethodCategoryGroup;
        TraverseAndCollect(rootGroup);

        FilterNodes();
    }

    private void TraverseAndCollect(ScenarioMethodCategoryGroup group)
    {
        foreach (var methodNode in group.Methods.Values)
        {
            if (IsCompatible(methodNode))
            {
                _allCompatibleNodes.Add(methodNode);
            }
        }

        foreach (var childGroup in group.Childrens.Values)
        {
            TraverseAndCollect(childGroup);
        }
    }

    private bool IsCompatible(ScenarioMethodNode node)
    {
        if (_sourceConnector is null) return true;
        IEnumerable<ConnectorItem> targetConnectors = _sourceConnector.ConnectorType == ConnectorType.Output 
            ? node.Input 
            : node.Output;

        if (_sourceConnector.ConnectorType == ConnectorType.Both)
        {
             targetConnectors = node.Input.Concat(node.Output);
        }

        foreach (var target in targetConnectors)
        {
             if (ScenarioGraph.CanConnect(_sourceConnector, target))
             {
                 return true;
             }
        }

        return false;
    }

    private void FilterNodes()
    {
        List<ScenarioMethodNode> results;
        if (string.IsNullOrWhiteSpace(SearchText))
        {
            results = _allCompatibleNodes;
        }
        else
        {
            if (_pinyinSearchItems is null || _searchLanguage != Lang.Current.Language)
            {
                _pinyinSearchItems = IndexService.CreatePinyinSearchItems(_allCompatibleNodes, node => Lang.Get(node.Title ?? ""));
                _searchLanguage = Lang.Current.Language;
            }
            results = IndexService.SearchPinyinItems(_pinyinSearchItems, SearchText);
            results.AddRange(_allCompatibleNodes.Except(results).Where(node =>
                node.Description.Contains(SearchText, StringComparison.OrdinalIgnoreCase) ||
                node.ScenarioMethod?.Method?.Name.Contains(SearchText, StringComparison.OrdinalIgnoreCase) == true ||
                node.ScenarioMethod?.MethodId?.Contains(SearchText, StringComparison.OrdinalIgnoreCase) == true).ToArray());
        }

        FilteredNodes = new(results.Select(node => new NodeSearchItemViewModel(node) { Detail = node.Description }));
        SelectedNode = FilteredNodes.FirstOrDefault();
    }

    [RelayCommand]
    public void ConfirmSelect(NodeSearchItemViewModel? item)
    {
        var nodeToUse = item ?? SelectedNode;
        if (nodeToUse == null) return;

        var newNode = (ScenarioMethodNode)nodeToUse.Node.Copy();
        newNode.Location = _location;
        _editorViewModel.Graph.Nodes.Add(newNode);
        _editorViewModel.IsModified = true;
        if (_sourceConnector is null)
        {
            CloseAction?.Invoke();
            return;
        }
        
        ConnectorItem? bestTarget = null;
        
        IEnumerable<ConnectorItem> candidates = _sourceConnector.ConnectorType == ConnectorType.Output 
            ? newNode.Input 
            : newNode.Output;
            
        if (_sourceConnector.ConnectorType == ConnectorType.Both)
             candidates = newNode.Input.Concat(newNode.Output);

        foreach (var target in candidates)
        {
            if (ScenarioGraph.CanConnect(_sourceConnector, target))
            {
                bestTarget = target;
                break;
            }
        }

        if (bestTarget != null)
        {
             _editorViewModel.Connect(_sourceConnector, bestTarget);
        }
        
        CloseAction?.Invoke();
    }
}
