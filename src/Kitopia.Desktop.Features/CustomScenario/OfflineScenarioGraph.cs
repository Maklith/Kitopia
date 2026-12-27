using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using CommunityToolkit.Mvvm.ComponentModel;
using Kitopia.Desktop.Features.Services.Plugin;
using Kitopia.Feature.Localization;
using NodifyM.Avalonia.ViewModelBase;

namespace Kitopia.Desktop.Features.CustomScenario;

// A projection of the graph envelope only. Method and value converters have their own
// reference scopes (including repeated $id values); never flatten or re-number them.
public sealed partial class OfflineScenarioGraph
{
    internal JsonObject Root { get; }
    public ObservableCollection<Node> Nodes { get; } = [];
    public ObservableCollection<Edge> Connections { get; } = [];

    private static JsonArray Items(JsonNode? value) =>
        (value is JsonObject wrapper ? wrapper["$values"] : value) as JsonArray ?? throw new JsonException();

    private static string Id(JsonObject value) => value["$id"]?.GetValue<string>() is { Length: > 0 } id
        ? id : throw new JsonException("$id");

    internal OfflineScenarioGraph(JsonObject root)
    {
        Root = root;
        if (root["AutoDependencyNames"] is { } names)
            foreach (var name in Items(names)) _ = name?.GetValue<string>();
        if (root["ExplicitDependencyRanges"] is { } explicitRanges)
            foreach (var pair in explicitRanges.AsObject()) _ = pair.Value?.GetValue<string>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var ports = new Dictionary<string, Port>(StringComparer.Ordinal);
        foreach (var item in Items(root["Nodes"]))
        {
            var raw = item as JsonObject ?? throw new JsonException("Nodes");
            var id = Id(raw);
            if (!ids.Add(id)) throw new JsonException(id);
            var node = new Node(raw, Nodes.Count >= 2);
            _ = (node.Title, node.Provider, node.MethodId);
            Nodes.Add(node);
            if (raw["$type"]?.GetValue<string>() == "KnotNode")
                node.Input.Add(ReadPort(raw["Connector"]));
            else
            {
                if (raw["$type"]?.GetValue<string>() != "ScenarioMethodNode" || raw["ScenarioMethod"] is not JsonObject)
                    throw new JsonException("ScenarioMethod");
                foreach (var port in Items(raw["Input"])) node.Input.Add(ReadPort(port));
                foreach (var port in Items(raw["Output"])) node.Output.Add(ReadPort(port));
            }

            Port ReadPort(JsonNode? value)
            {
                if (value is not JsonObject port || port["Source"]?["$ref"]?.GetValue<string>() != id ||
                    !ids.Add(Id(port))) throw new JsonException("Source");
                var projected = new Port(port, node);
                _ = (projected.Label, projected.TypeName);
                return ports[Id(port)] = projected;
            }
        }
        if (Nodes.Count < 2) throw new JsonException("Nodes");
        foreach (var item in Items(root["Connections"]))
        {
            var raw = item as JsonObject ?? throw new JsonException("Connections");
            Connections.Add(new Edge(raw, Resolve("Source"), Resolve("Target")));
            Port Resolve(string key) => raw[key]?["$ref"]?.GetValue<string>() is { } id && ports.TryGetValue(id, out var port)
                ? port : throw new JsonException(key);
        }
    }

    public sealed class Node : ObservableObject, INodePosition
    {
        internal JsonObject Raw { get; }
        public bool CanDelete { get; }
        public List<Port> Input { get; } = [];
        public List<Port> Output { get; } = [];
        public string? Provider => Raw["ScenarioMethod"]?["PluginInfo"]?["PluginBaseInfo"]?["NameSign"]?.GetValue<string>();
        public string? MethodId => (Raw["ScenarioMethod"]?["MethodId"] ?? Raw["ScenarioMethod"]?["Attribute"]?["Id"] ??
            Raw["ScenarioMethod"]?["MethodAbsolutelyName"])?.GetValue<string>();
        public bool CanReplace => CanDelete && Provider is { Length: > 0 };
        public string Label => Lang.Get(Title);
        private Point _location;
        public Point Location
        {
            get => _location;
            set
            {
                if (!double.IsFinite(value.X) || !double.IsFinite(value.Y)) throw new JsonException("Location");
                if (SetProperty(ref _location, value)) Raw["Location"] = value.ToString();
            }
        }
        public string Title
        {
            get => Raw["Title"]?.GetValue<string>() ?? "";
            set
            {
                if (Title == value) return;
                Raw["Title"] = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(Label));
            }
        }

        internal Node(JsonObject raw, bool canDelete)
        {
            Raw = raw;
            CanDelete = canDelete;
            var location = Point.Parse(raw["Location"]?.GetValue<string>() ?? "0, 0");
            if (!double.IsFinite(location.X) || !double.IsFinite(location.Y)) throw new JsonException("Location");
            // Preserve the original representation until the user actually moves the node.
            _location = location;
        }

        internal void Replace(string provider, string methodId)
        {
            var method = Raw["ScenarioMethod"]!.AsObject();
            method["PluginInfo"]!["PluginBaseInfo"]!["NameSign"] = provider;
            method["MethodId"] = methodId;
            OnPropertyChanged(nameof(Provider));
            OnPropertyChanged(nameof(MethodId));
        }
    }

    public sealed partial class Port(JsonObject raw, Node owner) : ObservableObject
    {
        internal JsonObject Raw { get; } = raw;
        internal Node Owner { get; } = owner;
        public string Label => Lang.Get(Raw["Title"]?.GetValue<string>() ?? "");
        public string? TypeName => Raw["InputObject"]?["SerializeType"]?.GetValue<string>();
        [ObservableProperty] private Point _anchor;
    }

    public sealed record Edge(JsonObject Raw, Port Source, Port Target);

    internal void Delete(Node node)
    {
        if (!node.CanDelete || !Nodes.Contains(node)) return;
        var incident = Connections.Where(e => e.Source.Owner == node || e.Target.Owner == node).ToArray();
        var removed = incident.Select(edge => edge.Raw).Append(node.Raw).ToHashSet();
        var ids = removed.Concat(node.Input.Concat(node.Output).Select(p => p.Raw))
            .Concat(new[] { node.Raw["Input"], node.Raw["Output"] }.OfType<JsonObject>())
            .Where(raw => raw.ContainsKey("$id")).Select(Id).ToHashSet(StringComparer.Ordinal);
        // Unknown metadata may refer to a removed object. Refuse the edit rather than
        // guessing how to rewrite a reference owned by an unavailable plugin.
        if (ReferencesRemoved(Root)) throw new JsonException("$ref");
        Nodes.Remove(node);
        Items(Root["Nodes"]).Remove(node.Raw);
        foreach (var edge in incident)
        {
            Connections.Remove(edge);
            Items(Root["Connections"]).Remove(edge.Raw);
        }
        foreach (var port in incident.SelectMany(e => new[] { e.Source, e.Target }).Distinct())
            if (port.Owner != node && !Connections.Any(e => e.Source == port || e.Target == port))
                port.Raw["IsConnected"] = false;
        RemoveUnusedRequirements(node.Provider, node.MethodId);

        bool ReferencesRemoved(JsonNode? item) => item switch
        {
            JsonObject obj when removed.Contains(obj) => false,
            JsonObject obj => obj["$ref"] is JsonValue value && value.TryGetValue<string>(out var id) && ids.Contains(id) ||
                              obj.Any(pair => ReferencesRemoved(pair.Value)),
            JsonArray array => array.Any(ReferencesRemoved),
            _ => false
        };
    }

    internal void Replace(Node node, string provider, string methodId)
    {
        if (!node.CanReplace || !Nodes.Contains(node) || string.IsNullOrWhiteSpace(methodId) ||
            provider == "Kitopia" || !ScenarioDependencies.IsValidDependencyName(provider))
            throw new JsonException("Provider / MethodId");
        var previous = (node.Provider, node.MethodId);
        node.Replace(provider, methodId);
        RemoveUnusedRequirements(previous.Provider, previous.MethodId);
    }

    private void RemoveUnusedRequirements(string? provider, string? methodId)
    {
        if (provider is null or "Kitopia" || Root["Dependencies"] is not JsonObject dependencies) return;
        if (dependencies[provider]?.GetValue<string>() == "[0.0.0-0,)") RemoveAutomatic(provider);
        // This bundled service is identifiable from the wire ID alone. Never infer service
        // requirements for arbitrary unavailable plugins from their serialized attributes.
        if (NeedsMedia(provider, methodId) && !Nodes.Any(n => NeedsMedia(n.Provider, n.MethodId)))
            RemoveAutomatic(PluginReleaseRules.HostBundledFfmpegPluginNameSign);

        static bool NeedsMedia(string? sign, string? id) => sign == PluginReleaseRules.HostBundledPluginNameSign &&
            id?.StartsWith("ffmpeg.", StringComparison.Ordinal) == true;

        void RemoveAutomatic(string sign)
        {
            if (Nodes.Any(n => n.Provider == sign) || UsesProvider(Root, sign)) return;
            if (Root["ExplicitDependencyRanges"] is JsonObject ranges && ranges[sign] is { } range)
            {
                dependencies[sign] = range.GetValue<string>();
                ranges.Remove(sign);
                return;
            }
            if (Root["AutoDependencyNames"] is not { } names) return;
            var automatic = Items(names);
            var entry = automatic.FirstOrDefault(n => n?.GetValue<string>() == sign);
            if (entry is null) return;
            dependencies.Remove(sign);
            automatic.Remove(entry);
        }

        // Do not relax explicit ranges or drop an automatic provider still used by
        // a trigger or serialized type (including nested generic arguments).
        static bool UsesProvider(JsonNode? value, string sign) => value switch
        {
            JsonObject obj => obj.Any(pair => UsesProvider(pair.Value, sign)),
            JsonArray array => array.Any(item => UsesProvider(item, sign)),
            JsonValue item when item.TryGetValue<string>(out var text) => text.Contains(sign + " ", StringComparison.Ordinal) ||
                text.StartsWith(sign + "_", StringComparison.Ordinal),
            _ => false
        };
    }
}
