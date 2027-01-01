using System.Numerics;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Avalonia;
using CommunityToolkit.Mvvm.ComponentModel;
using Kitopia.Desktop.Features.JsonConverter;
using PluginCore.CustomScenario;

namespace Kitopia.Desktop.Features.CustomScenario;

/// <summary>
/// 连接器类型枚举，定义连接器的输入输出属性
/// Connector type enumeration that defines input/output properties of connectors
/// </summary>
public enum ConnectorType
{
    /// <summary>输入连接器 / Input connector</summary>
    Input,
    
    /// <summary>输出连接器 / Output connector</summary>
    Output,
    
    /// <summary>双向连接器 / Bidirectional connector</summary>
    Both,
    
    /// <summary>自定义连接器 / Custom connector</summary>
    Custom
}

/// <summary>
/// 连接器项，表示场景节点的输入输出连接点
/// Connector item representing input/output connection points of scenario nodes
/// </summary>
public partial class ConnectorItem : ObservableRecipient
{
    [property: JsonConverter(typeof(PointJsonConverter))]
    [ObservableProperty]
    private Point _anchor;

    /// <summary>
    /// 输入对象数据 / Input object data
    /// </summary>
    [JsonConverter(typeof(CustomScenarioInputValueJsonConverter))]
    public required CustomScenarioValue InputObject { get; init; }
    // Derived from the draft's wires, never persisted as a declaration or plugin dependency.
    [JsonIgnore]
    public Type EffectiveType
    {
        get => field ?? InputObject.SerializeType;
        internal set => SetProperty(ref field, value);
    }

    [JsonIgnore]
    public PropertyChangedEventHandler? InputObjectHandler { get; set; }
    [ObservableProperty] private bool _isConnected;
    [ObservableProperty, JsonIgnore] [property: JsonIgnore] private bool _isNotUsed;
    [ObservableProperty] private ConnectorType _connectorType = ConnectorType.Input;

    /// <summary>
    /// 是否允许自身输入 / Whether self-input is allowed
    /// </summary>
    public bool OnlySelfInput { get; set; }

    /// <summary>
    /// 自动拆箱索引 / Auto unbox index
    /// </summary>
    public int AutoUnboxIndex { get; set; }
    
    /// <summary>
    /// 自动拆箱属性名称 / Auto unbox property name
    /// </summary>
    public string AutoUnboxPropertyName { get; set; } = string.Empty;

    /// <summary>
    /// 连接器标题 / Connector title
    /// </summary>
    public string? Title { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BindingName { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsOptional { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsAdvanced { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? EntrySource { get; init; }

    // One rule for the signature's '?' marker, preflight and execution.
    internal bool IsRequiredInput
    {
        get
        {
            if (IsOptional || ConnectorType != ConnectorType.Input || InputObject.SerializeType == typeof(NodeConnectorClass))
                return false;
            if (!InputObject.IsSelf || InputObject.SerializeType == typeof(BigInteger)) return true;
            if (Source is not ScenarioMethodNode { ScenarioMethod: { } method }) return false;
            if (method.Type == ScenarioMethodType.Default)
                return OnlySelfInput && BindingName is "filePath" or "directory" or "outputPath" or "files";
            if (method.Type == ScenarioMethodType.Action) return true;
            var parameter = method.Method?.GetParameters().FirstOrDefault(p => p.Name == BindingName);
            return parameter != null && (!parameter.HasDefaultValue || parameter.IsDefined(typeof(RequiredAttribute), false));
        }
    }

    internal bool IsMissingInput(ConnectorItem? source, ObservableCollection<ConnectionItem> connections,
        ILookup<ConnectorItem, ConnectorItem>? sources = null)
    {
        if (!IsRequiredInput) return false;
        // Trace only pass-through nodes. A real producer's value is unknown until execution.
        var literal = this;
        var remaining = connections.Count;
        while (source is not null)
        {
            if (remaining-- == 0) return true; // Malformed cycle in an unvalidated draft.
            switch (source.Source)
            {
                case KnotNodeViewModel knot:
                    if (knot.Connector is null) return true;
                    literal = knot.Connector;
                    break;
                case ScenarioMethodNode { ScenarioMethod.Type: ScenarioMethodType.Default, Input: [var constant] }:
                    literal = constant;
                    break;
                default:
                    return false;
            }
            source = (sources?[literal] ?? literal.GetSourceOrNextConnectorItems(connections, true)).FirstOrDefault();
        }
        if (!literal.InputObject.IsSelf) return true;
        return literal.InputObject.Value switch
        {
            null or DBNull => true,
            string text => string.IsNullOrWhiteSpace(text),
            // An explicitly empty list is a valid constant and a zero-iteration loop input.
            IReadOnlyList<string> { Count: 0 } => Source is ScenarioMethodNode
                { ScenarioMethod.Type: ScenarioMethodType.PluginMethod or ScenarioMethodType.Action },
            _ => false
        };
    }

    [JsonIgnore]
    public object? RuntimeValue => IsConnected && ConnectorType == ConnectorType.Input && InputObject.IsSelf
        ? _connectedValue : InputObject.Value;
    private object? _connectedValue;

    internal bool HidePreview { get; set; }

    [JsonIgnore]
    public ScenarioPreview? Preview
    {
        get;
        internal set => SetProperty(ref field, value);
    }

    partial void OnIsConnectedChanged(bool value)
    {
        if (value || ConnectorType == ConnectorType.Output) return;
        _connectedValue = null;
        Preview = null;
        if (!InputObject.IsSelf) InputObject.Value = null;
    }

    internal void Receive(object? value, ScenarioPreview? preview = null)
    {
        Preview = preview;
        if (value is int number && InputObject.SerializeType == typeof(double)) value = (double)number;
        if (value is int integer && InputObject.SerializeType == typeof(BigInteger)) value = new BigInteger(integer);
        if (InputObject.IsSelf && IsConnected && ConnectorType == ConnectorType.Input)
        {
            _connectedValue = value;
        }
        else InputObject.Value = value;
    }

    /// <summary>
    /// 支持的接口列表 / List of supported interfaces
    /// </summary>
    [JsonIgnore]
    public List<string>? Interfaces
    {
        get
        {
            var type = InputObject.ShowType;
            
            if (type.FullName == null || type.FullName.StartsWith("System.")) return null;
            List<string> interfaces = new();
            foreach (var @interface in type.GetInterfaces())
                if (@interface.FullName != null)
                    interfaces.Add(@interface.FullName);
            return interfaces;
        }
    }

    /// <summary>
    /// 连接器所属的源节点 / Source node that owns this connector
    /// </summary>
    public required ScenarioNodeBase Source { get; init; }

    /// <summary>
    /// 获取源连接器或下一个连接器项
    /// Get source connector items or next connector items
    /// </summary>
    /// <param name="connectionItems">连接项集合 / Collection of connection items</param>
    /// <param name="source">是否获取源连接器 / Whether to get source connectors</param>
    /// <returns>连接器项集合 / Collection of connector items</returns>
    public IEnumerable<ConnectorItem> GetSourceOrNextConnectorItems(
        ObservableCollection<ConnectionItem> connectionItems, bool source)
    {
        if (!source)
            return connectionItems.Where(e => e.Source == this)
                .Select(e => e.Target);

        return connectionItems.Where(e => e.Target == this)
            .Select(e => e.Source);
    }

    /// <summary>
    /// 获取源节点或下一个节点项
    /// Get source node items or next node items
    /// </summary>
    /// <param name="connectionItems">连接项集合 / Collection of connection items</param>
    /// <param name="source">是否获取源节点 / Whether to get source nodes</param>
    /// <returns>节点集合 / Collection of scenario nodes</returns>
    public IEnumerable<ScenarioNodeBase> GetSourceOrNextPointItems(
        ObservableCollection<ConnectionItem> connectionItems, bool source)
    {
        if (!source)
            return connectionItems.Where(e => e.Source == this)
                .Select(e => e.Target.Source);

        return connectionItems.Where(e => e.Target == this)
            .Select(e => e.Source.Source);
    }

    /// <summary>
    /// 是否为插件自定义输入连接器 / Whether this is a plugin custom input connector
    /// </summary>
    public bool IsPluginInputConnector { get; set; }
    
    /// <summary>
    /// 插件输入连接器实例 / Plugin input connector instance
    /// </summary>
    [JsonIgnore] public INodeInputConnector? PluginInputConnector { get; set; }
}
