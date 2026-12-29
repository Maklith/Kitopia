using System.ComponentModel;
using Avalonia;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Serilog;

namespace Kitopia.Desktop.Features.ViewModel.Windows;

public sealed partial class ProcessPickerNode(int id, int parentId, string name, string path) : ObservableObject
{
    public int ProcessId => id;
    public int ParentId => parentId;
    public string ProcessName => name;
    public string Path => path;
    internal List<ProcessPickerNode> Children { get; } = [];
    public bool HasChildren => Children.Count != 0;
    public Thickness Indent { get; internal set; }
    [ObservableProperty] private bool _expanded = true;
}

public sealed partial class ProcessPickerWindowViewModel(
    Func<CancellationToken, IEnumerable<ProcessPickerNode>> readProcesses) : ObservableObject
{
    private ProcessPickerNode[] _processes = [];
    private readonly List<ProcessPickerNode> _roots = [];

    [ObservableProperty] private IReadOnlyList<ProcessPickerNode> _rows = [];
    [ObservableProperty] private ProcessPickerNode? _selectedNode;
    [ObservableProperty] private string _filterText = string.Empty;
    [ObservableProperty] private bool _loadFailed;
    [ObservableProperty] private bool _isSearching;

    [RelayCommand]
    private async Task RefreshAsync(CancellationToken token)
    {
        LoadFailed = false;
        try
        {
            var processes = await Task.Run(() => readProcesses(token)
                .OrderBy(node => node.ProcessName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(node => node.ProcessId).ToArray(), token);
            token.ThrowIfCancellationRequested();
            SelectedNode = null;
            _processes = processes;
            _roots.Clear();
            var byId = processes.ToDictionary(node => node.ProcessId);
            foreach (var node in processes)
            {
                // A recycled parent PID can point back into its own branch.
                if (byId.TryGetValue(node.ParentId, out var parent) && !CreatesCycle(node, parent, byId))
                    parent.Children.Add(node);
                else
                    _roots.Add(node);
            }
            UpdateRows();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or UnauthorizedAccessException or IOException)
        {
            Log.Warning(error, "Unable to read running processes");
            LoadFailed = true;
        }
    }

    private static bool CreatesCycle(ProcessPickerNode node, ProcessPickerNode parent, Dictionary<int, ProcessPickerNode> byId)
    {
        var remaining = byId.Count;
        while (true)
        {
            if (parent == node || --remaining == 0) return true;
            if (!byId.TryGetValue(parent.ParentId, out var next)) return false;
            parent = next;
        }
    }

    partial void OnFilterTextChanged(string value) => UpdateRows();

    public void Toggle(ProcessPickerNode node)
    {
        node.Expanded = !node.Expanded;
        UpdateRows();
    }

    private void UpdateRows()
    {
        var query = FilterText.Trim();
        IsSearching = query.Length != 0;
        var selected = SelectedNode;
        var rows = new List<ProcessPickerNode>();
        if (IsSearching)
        {
            foreach (var node in _processes)
            {
                if (!node.ProcessName.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                    !node.Path.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                    !node.ProcessId.ToString().Contains(query, StringComparison.Ordinal)) continue;
                node.Indent = default;
                rows.Add(node);
            }
        }
        else
        {
            Append(_roots, 0);
        }
        Rows = rows;
        SelectedNode = selected != null && rows.Contains(selected) ? selected : null;

        void Append(List<ProcessPickerNode> nodes, int depth)
        {
            foreach (var node in nodes)
            {
                node.Indent = new Thickness(Math.Min(depth, 8) * 16, 0, 0, 0);
                rows.Add(node);
                if (node.Expanded) Append(node.Children, depth + 1);
            }
        }
    }
}
