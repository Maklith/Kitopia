using System.Text.Json;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Kitopia.Feature.Localization;

namespace Kitopia.Desktop.Features.CustomScenario.ViewModels.TaskEditor;

public sealed partial class OfflineScenarioEditorViewModel : ObservableObject
{
    private JsonObject _original;
    public CustomScenario Scenario { get; }
    public OfflineScenarioGraph Graph { get; }
    public ScenarioDependencyReport Dependencies => new(ScenarioDependencies.Inspect(Graph.Root),
        Lang.Get("lang.kitopia.requirements.offline"), provisional: true);
    [ObservableProperty] private OfflineScenarioGraph.Node? _selectedNode;
    [ObservableProperty] private string _provider = "";
    [ObservableProperty] private string _methodId = "";
    [ObservableProperty] private string _name;
    [ObservableProperty] private string _description;
    [ObservableProperty] private string? _status;
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(SaveCommand))] private bool _isModified;

    public OfflineScenarioEditorViewModel(CustomScenario scenario)
    {
        Scenario = scenario;
        _original = scenario.OfflineDocument ?? throw new InvalidOperationException();
        Graph = new OfflineScenarioGraph(_original.DeepClone().AsObject());
        _name = scenario.Name;
        _description = scenario.Description;
        foreach (var node in Graph.Nodes)
            node.PropertyChanged += (_, _) => IsModified = true;
        SelectedNode = Graph.Nodes.FirstOrDefault(node => node.CanReplace) ?? Graph.Nodes[0];
    }

    partial void OnSelectedNodeChanged(OfflineScenarioGraph.Node? value)
    {
        Provider = value?.Provider ?? "";
        MethodId = value?.MethodId ?? "";
    }

    partial void OnNameChanged(string value) => IsModified = true;
    partial void OnDescriptionChanged(string value) => IsModified = true;
    partial void OnIsModifiedChanged(bool value) => Status = null;

    [RelayCommand]
    private void Delete()
    {
        if (SelectedNode is not { CanDelete: true } node) return;
        try
        {
            Graph.Delete(node);
            OnPropertyChanged(nameof(Dependencies));
            SelectedNode = Graph.Nodes[0];
            IsModified = true;
            Status = null;
        }
        catch (JsonException error) { Status = error.Message; }
    }

    [RelayCommand]
    private void Replace()
    {
        if (SelectedNode is not { CanReplace: true } node) return;
        try
        {
            Graph.Replace(node, Provider.Trim(), MethodId.Trim());
            OnPropertyChanged(nameof(Dependencies));
            Status = null;
        }
        catch (JsonException error) { Status = error.Message; }
    }

    [RelayCommand(CanExecute = nameof(IsModified))]
    private void Save()
    {
        try
        {
            if (Name != Graph.Root["Name"]?.GetValue<string>()) Graph.Root["Name"] = Name;
            if (Description != (Graph.Root["Description"]?.GetValue<string>() ?? "")) Graph.Root["Description"] = Description;
            CustomScenarioManger.SaveOffline(Scenario, _original, Graph);
            _original = Scenario.OfflineDocument!;
            IsModified = false;
            Status = Lang.Get("lang.kitopia.saved");
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Status = Lang.Format("lang.kitopia.messages.unable_to_save_scenario_value_value", Name, error.Message);
        }
    }
}
