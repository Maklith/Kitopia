using CommunityToolkit.Mvvm.ComponentModel;
using Kitopia.Feature.Localization;
using PluginCore.CustomScenario;

namespace Kitopia.Desktop.Features.CustomScenario.ViewModels.TaskEditor;

public sealed partial class NodeSearchItemViewModel : ObservableObject
{
    public ScenarioMethodNode Node { get; }
    public string Category { get; }
    public string Title => Node.Title;
    public string DisplayName => Lang.Get(Title ?? "");
    public string Detail => Node.Description;
    public ConnectorItem[] Ports { get; }
    public bool CanSwitchPort => Ports.Length > 1;
    internal int MatchRank { get; }
    internal bool Primary { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PortLabel))]
    [NotifyPropertyChangedFor(nameof(Signature))]
    private ConnectorItem? _port;

    public string PortLabel
    {
        get
        {
            if (Port is not { } port) return "";
            var label = $"{Lang.Get(port.Title ?? port.BindingName ?? "")} · {TypeName(port)}";
            if (!CanSwitchPort) return label;
            // Keep the canvas order even when compatibility ranking reorders the choices.
            var ports = port.ConnectorType == ConnectorType.Output ? Node.Output : Node.Input;
            return $"#{ports.IndexOf(port) + 1}  {label}";
        }
    }

    public string Signature
    {
        get
        {
            var input = Port is { ConnectorType: ConnectorType.Input } ? Port : FirstData(Node.Input);
            var output = Port is { ConnectorType: ConnectorType.Output } ? Port : FirstData(Node.Output);
            return string.Join(" → ", new[] { input, output }.OfType<ConnectorItem>().Select(TypeName));
        }
    }

    internal NodeSearchItemViewModel(ScenarioMethodNode node, string category, ConnectorItem? source)
    {
        Node = node;
        Category = category;
        if (source is null)
        {
            Ports = [];
            return;
        }

        IEnumerable<ConnectorItem> candidates = source.ConnectorType switch
        {
            ConnectorType.Output => node.Input,
            ConnectorType.Input => node.Output,
            _ => node.Input.Concat(node.Output)
        };
        Ports = candidates.Where(target => ScenarioGraph.CanConnect(source, target))
            .OrderBy(target => Rank(source, target)).ThenBy(target => target.IsAdvanced)
            .ThenBy(target => target.IsOptional).ToArray();
        _port = Ports.FirstOrDefault();
        if (_port is null) return;
        MatchRank = Rank(source, _port);
        Primary = _port == FirstData(_port.ConnectorType == ConnectorType.Output ? node.Output : node.Input);
    }

    private static ConnectorItem? FirstData(IEnumerable<ConnectorItem> ports) =>
        ports.FirstOrDefault(p => p.InputObject.SerializeType != typeof(NodeConnectorClass) && !p.OnlySelfInput);

    internal static string TypeName(ConnectorItem port)
    {
        var type = port.InputObject.SerializeType;
        var label = ScenarioMethod.InputLabel(type);
        if (label != type.FullName) return Lang.Get(label);
        if (type.IsGenericType)
            return $"{type.Name.Split('`')[0]}<{string.Join(", ", type.GenericTypeArguments.Select(t => t.Name))}>";
        return type.Name;
    }

    private static int Rank(ConnectorItem source, ConnectorItem target)
    {
        if (source.ConnectorType == ConnectorType.Input || target.ConnectorType == ConnectorType.Output)
            (source, target) = (target, source);
        var from = source.InputObject.SerializeType;
        var to = target.InputObject.SerializeType;
        if (from == to) return 0;
        if (from == typeof(object)) return 4;
        if (to == typeof(object)) return 3;
        return to.IsAssignableFrom(from) ? 1 : 2;
    }

    public void NextPort()
    {
        if (CanSwitchPort) Port = Ports[(Array.IndexOf(Ports, Port) + 1) % Ports.Length];
    }
}
