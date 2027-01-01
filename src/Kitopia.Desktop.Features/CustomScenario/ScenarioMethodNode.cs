using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Numerics;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia;
using CommunityToolkit.Mvvm.ComponentModel;
using Kitopia.Desktop.Features.JsonConverter;
using Kitopia.Feature.Localization;
using Kitopia.Desktop.Features.Utils;
using Microsoft.Extensions.DependencyInjection;
using NodifyM.Avalonia.ViewModelBase;
using PluginCore;
using PluginCore.CustomScenario;
using PluginCore.CustomScenario.Attribute.Scenario;
using PluginCore.SearchWindow.InputData;

namespace Kitopia.Desktop.Features.CustomScenario;

/// <summary>
/// 节点状态枚举，表示场景节点的验证和执行状态
/// Node status enumeration representing the validation and execution state of scenario nodes
/// </summary>
public enum NodeStatus
{
    /// <summary>未验证状态 / Unverified state</summary>
    Unverified,

    /// <summary>已验证状态 / Verified state</summary>
    Verified,

    /// <summary>错误状态 / Error state</summary>
    Error,

    /// <summary>初步验证状态 / Preliminary verified state</summary>
    PreliminaryVerified,
    Running
}

[JsonDerivedType(typeof(ScenarioNodeBase), "base")]
[JsonDerivedType(typeof(ScenarioMethodNode), "ScenarioMethodNode")]
[JsonDerivedType(typeof(KnotNodeViewModel), "KnotNode")]
public partial class ScenarioNodeBase : ObservableRecipient,INodePosition
{
    [property: JsonConverter(typeof(PointJsonConverter))]
    [JsonConverter(typeof(PointJsonConverter))]
    [ObservableProperty]
    private Point _location;

    [ObservableProperty] private string? _title;
    [ObservableProperty, JsonIgnore] [property: JsonIgnore] private NodeStatus status = NodeStatus.Unverified;
    [ObservableProperty, JsonIgnore] [property: JsonIgnore] private string? _runError;

    public virtual bool Invoke(CancellationToken cancellationToken, ObservableCollection<ConnectionItem> connections,
        ObservableDictionary<string, CustomScenarioValue> values,
        ObservableDictionary<string, CustomScenarioValue> tempValues,
        ObservableDictionary<string, CustomScenarioValue> inputValues)
    {
        return false;
    }

    public virtual ValueTask<bool> InvokeAsync(CancellationToken cancellationToken,
        ObservableCollection<ConnectionItem> connections,
        ObservableDictionary<string, CustomScenarioValue> values,
        ObservableDictionary<string, CustomScenarioValue> tempValues,
        ObservableDictionary<string, CustomScenarioValue> inputValues)
    {
        return new ValueTask<bool>(Invoke(cancellationToken, connections, values, tempValues, inputValues));
    }

    public virtual IEnumerable<ScenarioNodeBase> GetForwardNodes(
        ObservableCollection<ConnectionItem> connections)
    {
        yield break;
    }

    public virtual IEnumerable<ScenarioNodeBase> GetBackwardNodes(
        ObservableCollection<ConnectionItem> connections)
    {
        yield break;
    }

    public virtual bool InputDataIsEnough(ObservableCollection<ConnectionItem> connections)
    {
        return false;
    }

    public virtual bool IsUsed(ObservableCollection<ConnectionItem> connections)
    {
        return false;
    }

    public virtual void ResetData()
    {
    }

    public virtual void ConnectorInit()
    {
    }

    public virtual bool IsUseThePlugin(string plugStr)
    {
        return false;
    }

    public virtual ScenarioNodeBase? Copy()
    {
        return null;
    }
}

public partial class KnotNodeViewModel : ScenarioNodeBase
{
    [ObservableProperty] private ConnectorItem? connector;

    public override bool InputDataIsEnough(ObservableCollection<ConnectionItem> connections)
    {
        return connections.Any(e => e.Target == Connector);
    }

    public override bool Invoke(CancellationToken cancellationToken, ObservableCollection<ConnectionItem> connections,
        ObservableDictionary<string, CustomScenarioValue> values,
        ObservableDictionary<string, CustomScenarioValue> tempValues,
        ObservableDictionary<string, CustomScenarioValue> inputValues)
    {
        return Connector is { } port && Forward(port.GetSourceOrNextConnectorItems(connections, false));
    }

    internal bool Forward(IEnumerable<ConnectorItem> targets)
    {
        if (Connector is not { } port) return false;
        foreach (var target in targets) target.Receive(port.InputObject.Value, port.Preview);
        return true;
    }

    public override IEnumerable<ScenarioNodeBase> GetForwardNodes(
        ObservableCollection<ConnectionItem> connections)
    {
        if (Connector is null) yield break;
        foreach (var sourceSource in Connector.GetSourceOrNextPointItems(connections, false)) yield return sourceSource;
    }

    public override IEnumerable<ScenarioNodeBase> GetBackwardNodes(
        ObservableCollection<ConnectionItem> connections)
    {
        if (Connector is null) yield break;
        foreach (var sourceSource in Connector.GetSourceOrNextPointItems(connections, true)) yield return sourceSource;
    }

    public override bool IsUsed(ObservableCollection<ConnectionItem> connections)
    {
        return Connector is { } port && connections.Any(e => e.Source == port || e.Target == port);
    }

    public override ScenarioNodeBase Copy()
    {
        if (Connector is null) throw new InvalidOperationException(nameof(Connector));
        var item = new KnotNodeViewModel
        {
            Title = Title,
            Location = new Point(Location.X, Location.Y)
        };
        item.Connector = new ConnectorItem
        {
            Anchor = new Point(Connector.Anchor.X, Connector.Anchor.Y),
            Source = item,
            Title = Connector.Title,
            ConnectorType = Connector.ConnectorType,
            InputObject = new CustomScenarioValue
            {
                ShowType = Connector.InputObject.ShowType,
                SerializeType = Connector.InputObject.SerializeType
            }
        };
        return item;
    }
}

public partial class ScenarioMethodNode : ScenarioNodeBase, IJsonOnDeserialized
{
    [JsonIgnore] [property: JsonIgnore] [ObservableProperty]
    private TimeSpan _invokeTime = TimeSpan.Zero;

    [ObservableProperty] private ObservableCollection<ConnectorItem> input = new();
    [ObservableProperty] private ObservableCollection<ConnectorItem> output = new();

    [JsonConverter(typeof(ScenarioMethodJsonCtr))]
    public ScenarioMethod? ScenarioMethod { get; set; }

    [ObservableProperty] private bool _pinPreview;
    [ObservableProperty] private bool _showAdvanced;
    [JsonIgnore] public bool HasAdvanced => Input.Any(port => port.IsAdvanced) || Output.Any(port => port.IsAdvanced);

    internal void RefreshEntryOptions() => OnPropertyChanged(nameof(HasAdvanced));

    [JsonIgnore]
    public ScenarioPreview? Preview => PreviewPort?.Preview;

    internal ConnectorItem? PreviewPort => ScenarioMethod?.Type == ScenarioMethodType.ForEach ? Output.LastOrDefault() :
        Output.FirstOrDefault(port => port.Preview?.Thumbnail != null) ??
        Input.FirstOrDefault(port => port.Preview?.Thumbnail != null) ??
        Output.FirstOrDefault(port => port.Preview != null);

    [JsonIgnore]
    public string Description
    {
        get
        {
            var key = ScenarioMethod?.DescriptionKey ?? $"{Title}.description";
            var text = Lang.Get(key);
            if (!string.IsNullOrWhiteSpace(text) && (!key.StartsWith("lang.") || text != key) &&
                !text.EndsWith(".description", StringComparison.Ordinal)) return text;
            var inputs = string.Join(", ", Input.Where(port => port.InputObject.SerializeType != typeof(NodeConnectorClass))
                .Select(port => Lang.Get(port.Title ?? "")));
            var outputs = string.Join(", ", Output.Where(port => port.InputObject.SerializeType != typeof(NodeConnectorClass))
                .Select(port => Lang.Get(port.Title ?? "")));
            return string.Join(" → ", new[] { inputs, outputs }.Where(part => part.Length > 0));
        }
    }

    void IJsonOnDeserialized.OnDeserialized()
    {
        if (ScenarioMethod is not { Type: ScenarioMethodType.PluginMethod }) return;
        var method = ScenarioMethod.Method ?? throw new JsonException(nameof(ScenarioMethod.Method));
        var current = ScenarioMethod.Attribute ?? throw new JsonException(nameof(ScenarioMethod.Attribute));
        var previous = ScenarioMethod.PreviousAttribute ?? current;

        var methodInfo = $"{method.DeclaringType?.FullName}.{method.Name} (ID: {ScenarioMethod.MethodId ?? "<none>"})";
        void Invalid(string detail) => throw new CustomScenarioLoadFromJsonException(
            CustomScenarioLoadFromJsonFailedType.方法未找到, ScenarioMethod.PluginInfo?.ToPlgString() ?? "Kitopia",
            $"{methodInfo}: {detail}");

        void ValidatePorts(ObservableCollection<ConnectorItem> ports, ConnectorType direction)
        {
            if (ports is null || ports.Count == 0) Invalid($"缺少 {direction} 端口");
            for (var i = 0; i < ports!.Count; i++)
            {
                var port = ports[i];
                if (port?.InputObject?.SerializeType is null || port.Source != this || port.ConnectorType != direction ||
                    (port.InputObject.SerializeType == typeof(NodeConnectorClass)) != (i == 0) ||
                    (port.InputObject.ShowType == typeof(NodeConnectorClass)) != (i == 0) ||
                    (port.AutoUnboxIndex == 0) != string.IsNullOrEmpty(port.AutoUnboxPropertyName) ||
                    i == 0 && (port.AutoUnboxIndex != 0 || port.BindingName is not null) ||
                    direction == ConnectorType.Output && port.BindingName is not null ||
                    port.IsPluginInputConnector && (i == 0 || direction != ConnectorType.Input || port.AutoUnboxIndex != 0))
                    Invalid($"{direction} 端口 {i} 无效");
            }
        }
        ValidatePorts(Input, ConnectorType.Input);
        ValidatePorts(Output, ConnectorType.Output);

        // Upgrade default display metadata without replacing connectors or user-defined labels.
        if (Title == previous.Name) Title = current.Name;
        if (Input[0].Title == "流输入") Input[0].Title = "lang.kitopia.stream_input";
        if (Output[0].Title == "流输出") Output[0].Title = "lang.kitopia.stream_output";

        var index = 1;
        var autoUnboxIndex = 0;
        var parameters = method.GetParameters();
        foreach (var parameter in parameters)
        {
            if (parameter.ParameterType == typeof(CancellationToken) ||
                Nullable.GetUnderlyingType(parameter.ParameterType) == typeof(CancellationToken)) continue;
            if (ScenarioMethod.HasLocalItemInputs && parameter.ParameterType == typeof(object[])) continue;
            if (index >= Input.Count)
            {
                if (!parameter.HasDefaultValue || parameter.ParameterType.GetCustomAttribute<AutoUnbox>() is not null)
                    Invalid($"输入参数 {parameter.Name} 缺失");
                Input.Add(ScenarioMethod.CreateInput(this, parameter));
            }
            if (parameter.ParameterType.GetCustomAttribute<AutoUnbox>() is not null)
            {
                var group = Input[index].AutoUnboxIndex;
                if (group != ++autoUnboxIndex) Invalid($"输入参数 {parameter.Name} 的自动展开端口缺失");
                var properties = parameter.ParameterType.GetProperties()
                    .Where(property => property.GetCustomAttribute<AutoUnboxProperty>() is not null)
                    .ToArray();
                var connectors = Input.Skip(index).TakeWhile(connector => connector.AutoUnboxIndex == group).ToArray();
                if (connectors.Length != properties.Length ||
                    connectors.Any(connector => string.IsNullOrWhiteSpace(connector.AutoUnboxPropertyName)))
                    Invalid($"输入参数 {parameter.Name} 的自动展开属性数量不匹配");
                foreach (var connector in connectors)
                {
                    var property = properties.FirstOrDefault(item => item.Name == connector.AutoUnboxPropertyName);
                    if (property is null || connector.BindingName is not null || connector.InputObject.SerializeType != property.PropertyType)
                        Invalid($"输入参数 {parameter.Name} 的自动展开属性 {connector.AutoUnboxPropertyName} 类型不匹配");
                    UpgradeParameter(connector, connector.AutoUnboxPropertyName);
                }
                if (properties.Any(property => connectors.All(connector => connector.AutoUnboxPropertyName != property.Name)))
                    Invalid($"输入参数 {parameter.Name} 的自动展开属性不完整");
                index += connectors.Length;
            }
            else
            {
                var connector = Input[index++];
                if (connector.AutoUnboxIndex != 0 || parameter.ParameterType != connector.InputObject.SerializeType)
                    Invalid($"输入参数 {parameter.Name} 类型不兼容，已保存类型为 {connector.InputObject.SerializeType.FullName}");
                var savedName = connector.BindingName;
                if (savedName is null)
                {
                    // Legacy labels can confirm an unchanged input, never supply an alias.
                    if (connector.Title != previous.GetParameterName(parameter.Name))
                        Invalid($"无法确认输入参数 {parameter.Name} 的绑定");
                }
                else if (savedName != parameter.Name)
                {
                    // Invocation is positional. An alias cannot move a port or steal another parameter's name.
                    bool ClaimsAlias(ParameterInfo candidate) => candidate.GetCustomAttributes<ScenarioInputAliasAttribute>(false)
                        .Any(alias => alias.Name == savedName);
                    if (string.IsNullOrWhiteSpace(savedName) || !ClaimsAlias(parameter) ||
                        parameters.Any(other => other != parameter && (other.Name == savedName || ClaimsAlias(other))))
                        Invalid($"输入参数 {parameter.Name} 绑定不匹配: {savedName}");
                }
                var custom = parameter.GetCustomAttribute<CustomNodeInputType>();
                if (connector.IsPluginInputConnector != (custom is not null) ||
                    custom is not null && connector.InputObject.ShowType != custom.Type)
                    Invalid($"输入参数 {parameter.Name} 的自定义端口不匹配");
                connector.BindingName = parameter.Name;
                UpgradeParameter(connector, parameter.Name, savedName);
                if (ScenarioMethod.HasLocalItemInputs && index == 2)
                {
                    connector.InputObject.ShowType = typeof(SearchViewItem);
                    if (!connector.IsConnected && connector.InputObject.Value is null)
                        connector.InputObject.IsSelf = true;
                }
            }
        }

        if (index != Input.Count && (!ScenarioMethod.HasLocalItemInputs ||
            Input.Skip(index).Any(port => port.AutoUnboxIndex != 0 || port.IsPluginInputConnector)))
            Invalid("存在多余或无效的输入端口");

        // The original image-save nodes returned void. Other missing outputs are not a migration.
        if (Output.Count == 1 && ScenarioMethod.PluginInfo?.PluginBaseInfo.NameSign is (null or "kitopiaex") &&
            ScenarioMethod.MethodId is ("保存图片到文件" or "保存图片到指定位置" or "保存图片到指定位置并打开保存目录") &&
            ScenarioMethod.TryGetReturnValueType(method.ReturnType, out var returnType) && returnType == typeof(string))
            Output.Add(new ConnectorItem
            {
                Source = this,
                ConnectorType = ConnectorType.Output,
                Title = current.GetParameterName("return"),
                InputObject = new CustomScenarioValue { SerializeType = returnType }
            });

        var hasReturn = ScenarioMethod.TryGetReturnValueType(method.ReturnType, out var savedReturnType);
        var savedOutputs = Output.Skip(1).ToArray();
        if (!hasReturn)
        {
            if (savedOutputs.Length != 0) Invalid("无返回值的方法保存了返回端口");
        }
        else if (savedReturnType.GetCustomAttribute<AutoUnbox>() is not null)
        {
            var properties = savedReturnType.GetProperties()
                .Where(property => property.GetCustomAttribute<AutoUnboxProperty>() is not null)
                .ToArray();
            // A picker used to return one scalar. Keep its connector identity and all existing edges.
            if (ScenarioMethod.PluginInfo?.PluginBaseInfo.NameSign == "kitopiaex" &&
                ScenarioMethod.MethodId is "interaction.pick-file" or "interaction.pick-files" or
                    "interaction.pick-save-path" or "interaction.pick-folder" &&
                savedOutputs is [var original] && string.IsNullOrEmpty(original.AutoUnboxPropertyName) &&
                properties is [var first, { Name: "Confirmed" } confirmed] && first.PropertyType == original.InputObject.SerializeType)
            {
                if (original.Title == previous.GetParameterName("return")) original.Title = current.GetParameterName(first.Name);
                original.AutoUnboxPropertyName = first.Name;
                original.AutoUnboxIndex = 1;
                Output.Add(new ConnectorItem
                {
                    Source = this, ConnectorType = ConnectorType.Output, AutoUnboxIndex = 1,
                    AutoUnboxPropertyName = confirmed.Name, Title = current.GetParameterName(confirmed.Name),
                    InputObject = new CustomScenarioValue(confirmed.PropertyType, null)
                });
                savedOutputs = Output.Skip(1).ToArray();
            }
            if (savedOutputs.Length != properties.Length ||
                savedOutputs.Any(connector => connector.AutoUnboxIndex != autoUnboxIndex + 1 ||
                    string.IsNullOrWhiteSpace(connector.AutoUnboxPropertyName)))
                Invalid("返回值的自动展开属性数量不匹配");
            foreach (var connector in savedOutputs)
            {
                var property = properties.FirstOrDefault(item => item.Name == connector.AutoUnboxPropertyName);
                if (property is null || connector.InputObject.SerializeType != property.PropertyType)
                    Invalid($"返回值的自动展开属性 {connector.AutoUnboxPropertyName} 类型不匹配");
            }
            if (properties.Any(property => savedOutputs.All(connector => connector.AutoUnboxPropertyName != property.Name)))
                Invalid("返回值的自动展开属性不完整");
        }
        else
        {
            if (savedOutputs.Length != 1 || savedOutputs[0].AutoUnboxIndex != 0)
                Invalid("普通返回值端口数量不匹配");
            if (savedOutputs[0].InputObject.SerializeType != savedReturnType)
                Invalid($"返回类型不匹配，当前类型为 {savedReturnType.FullName}，已保存类型为 {savedOutputs[0].InputObject.SerializeType.FullName}");
        }

        foreach (var connector in Output.Skip(1))
            UpgradeParameter(connector, string.IsNullOrEmpty(connector.AutoUnboxPropertyName)
                ? "return" : connector.AutoUnboxPropertyName);
        ScenarioMethod.PreviousAttribute = null;

        void UpgradeParameter(ConnectorItem connector, string? name, string? savedName = null)
        {
            if (name is null || connector.Title != previous.GetParameterName(savedName ?? name)) return;
            var label = current.GetParameterName(name);
            if (savedName is not null && savedName != name || label.StartsWith("lang.", StringComparison.Ordinal))
                connector.Title = label;
        }
    }

    public override bool Invoke(CancellationToken cancellationToken, ObservableCollection<ConnectionItem> connections,
        ObservableDictionary<string, CustomScenarioValue> values,
        ObservableDictionary<string, CustomScenarioValue> tempValues,
        ObservableDictionary<string, CustomScenarioValue> inputValues)
    {
        return InvokeAsync(cancellationToken, connections, values, tempValues, inputValues)
            .GetAwaiter()
            .GetResult();
    }

    internal (CustomScenarioValue? Variable, string? Error) ResolveVariable(
        ObservableDictionary<string, CustomScenarioValue> values,
        ObservableDictionary<string, CustomScenarioValue> tempValues,
        ObservableDictionary<string, CustomScenarioValue> inputValues)
    {
        var declarations = ScenarioMethod?.Type switch
        {
            ScenarioMethodType.VariableGet or ScenarioMethodType.VariableSet => values,
            ScenarioMethodType.TempVariableGet or ScenarioMethodType.TempVariableSet => tempValues,
            ScenarioMethodType.InputVariableGet => inputValues,
            _ => null
        };
        if (declarations == null) return default;
        if (ScenarioMethod?.ValueName is not { } name || !declarations.TryGetValue(name, out var variable))
            return (null, "missing_declaration");
        // Temporary ports are intentionally dynamic, regardless of the declaration's initial type.
        if (ScenarioMethod.Type == ScenarioMethodType.VariableSet &&
            Input.ElementAtOrDefault(1)?.InputObject.SerializeType != variable.SerializeType ||
            ScenarioMethod.Type is ScenarioMethodType.VariableGet or ScenarioMethodType.InputVariableGet &&
            Output.ElementAtOrDefault(1)?.InputObject.SerializeType != variable.SerializeType)
            return (null, "changed_declaration_type");
        return (variable, null);
    }

    internal string DeclarationMessage(string code) => code == "changed_declaration_type"
        ? $"{ScenarioMethod?.ValueName}: {Lang.Get("lang.kitopia.type_mismatch")}"
        : Lang.Format("lang.kitopia.flow.invalidField", ScenarioMethod?.ValueName ?? Lang.Get("lang.kitopia.variable_name"));

    public override ValueTask<bool> InvokeAsync(CancellationToken cancellationToken,
        ObservableCollection<ConnectionItem> connections,
        ObservableDictionary<string, CustomScenarioValue> values,
        ObservableDictionary<string, CustomScenarioValue> tempValues,
        ObservableDictionary<string, CustomScenarioValue> inputValues) =>
        InvokeWithTargetsAsync(cancellationToken, connections.ToLookup(e => e.Source, e => e.Target), values, tempValues, inputValues);

    internal async ValueTask<bool> InvokeWithTargetsAsync(CancellationToken cancellationToken,
        ILookup<ConnectorItem, ConnectorItem> targets,
        ObservableDictionary<string, CustomScenarioValue> values,
        ObservableDictionary<string, CustomScenarioValue> tempValues,
        ObservableDictionary<string, CustomScenarioValue> inputValues)
    {
        if (ScenarioMethod is null) return false;
        var start = Stopwatch.GetTimestamp();
        //生成本节点所有数据
        switch (ScenarioMethod.Type)
        {
            case ScenarioMethodType.Action:
            {
                if (!string.IsNullOrEmpty(ScenarioMethod.ValueName))
                {
                    var registry = ServiceManager.RequiredServices.GetRequiredService<IActionRegistry>();
                    var id = ScenarioMethod.ValueName;
                    var targetAction = registry.Find(id) ?? throw new KeyNotFoundException(Lang.Get(Title ?? id));
                    var definition = targetAction.Definition;
                    var parameters = new Dictionary<string, object?>(StringComparer.Ordinal);
                    foreach (var parameter in definition.Inputs)
                    {
                        var name = ScenarioMethod.IsCaptureAlias(definition, parameter) ? "image" : parameter.Name;
                        var value = Input.FirstOrDefault(port => port.BindingName == name)?.RuntimeValue;
                        if (value is null) continue;
                        parameters[parameter.Name] = parameter.Type == ActionInputType.Image && value is ScreenCaptureResult capture
                            ? capture.Source : value;
                    }
                    if (targetAction is CustomScenario && Output.Count > 1)
                    {
                        Output[1].InputObject.Value = "";
                        parameters.Add(ScenarioRunInputs.ResultCallbackKey, (Action<string>)(result => Output[1].InputObject.Value = result));
                    }
                    if (id == "kitopia/ocr") parameters["recognizedText"] = (Action<string>)(text => Output[1].InputObject.Value = text);
                    await registry.ExecuteAsync(id, new ActionContext(ActionOrigin.Scenario, parameters), cancellationToken)
                        .ConfigureAwait(false);
                    break;
                }
                var actionId = Input.Count > 1 ? Input[1].RuntimeValue as string : null;
                if (string.IsNullOrWhiteSpace(actionId))
                    throw new InvalidOperationException("情景动作节点缺少 actionId。");

                var configuredInput = Input.Count > 2 ? Input[2].RuntimeValue : null;
                var configuredInputs = configuredInput switch
                {
                    string json => ParseActionInputs(json),
                    IReadOnlyDictionary<string, object?> inputs => inputs,
                    IDictionary<string, object?> inputs => new Dictionary<string, object?>(inputs, StringComparer.Ordinal),
                    null => null,
                    _ => throw new InvalidOperationException("情景动作输入必须是 JSON 对象或字符串键的字典.")
                };

                var actionRegistry = ServiceManager.RequiredServices.GetRequiredService<IActionRegistry>();
                var action = actionRegistry.Find(actionId) ??
                             throw new KeyNotFoundException($"统一动作 '{actionId}' 未注册。");
                var actionInputs = configuredInputs is null
                    ? new Dictionary<string, object?>(StringComparer.Ordinal)
                    : new Dictionary<string, object?>(StringComparer.Ordinal);
                var ownedImages = new List<OpenCvSharp.Mat>();
                try
                {
                    foreach (var pair in configuredInputs ?? new Dictionary<string, object?>())
                    {
                        var definition = action.Definition.Inputs.FirstOrDefault(input => input.Name == pair.Key);
                        actionInputs[pair.Key] = pair.Value is JsonElement json
                            ? ConvertActionInput(json, definition?.Type, ownedImages)
                            : pair.Value;
                    }

                    await actionRegistry.ExecuteAsync(actionId,
                        new ActionContext(ActionOrigin.Scenario, actionInputs), cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    foreach (var image in ownedImages) image.Dispose();
                }
                break;
            }
            case ScenarioMethodType.PluginMethod:
            {
                if (ScenarioMethod.Method is not { } method) return false;
                List<object?> list = new();
                var index = 1;
                foreach (var parameterInfo in method.GetParameters())
                {
                    if (parameterInfo.ParameterType == typeof(CancellationToken) ||
                        Nullable.GetUnderlyingType(parameterInfo.ParameterType) == typeof(CancellationToken))
                    {
                        list.Add(cancellationToken);
                        continue;
                    }

                    if (ScenarioMethod.HasLocalItemInputs && parameterInfo.ParameterType == typeof(object[]))
                    {
                        list.Add(Input.Skip(index).Select(connector => connector.RuntimeValue).ToArray());
                        index = Input.Count;
                        continue;
                    }

                    if (parameterInfo.ParameterType.GetCustomAttribute(typeof(AutoUnbox)) is not null)
                    {
                        if (index >= Input.Count) return false;
                        var autoUnboxIndex = Input[index].AutoUnboxIndex;
                        var instance = parameterInfo.ParameterType.GetConstructor([])
                            ?.Invoke([]);
                        if (instance is null)
                            return false;

                        while (Input.Count > index && Input[index].AutoUnboxIndex == autoUnboxIndex)
                        {
                            var item = Input[index];
                            var property = parameterInfo.ParameterType.GetProperty(Input[index].AutoUnboxPropertyName);
                            if (property is null) return false;
                            property.SetValue(instance, item.RuntimeValue);
                            index++;
                        }

                        list.Add(instance);
                        continue;
                    }

                    if (index >= Input.Count)
                    {
                        if (!parameterInfo.HasDefaultValue) return false;
                        list.Add(parameterInfo.DefaultValue);
                        continue;
                    }

                    var input = Input[index++];
                    var inputObject = input.RuntimeValue;
                    if (parameterInfo.Name == "path" && parameterInfo.HasDefaultValue &&
                        ScenarioNodePresentation.Key(this) is "保存图片到文件" or "image.save" &&
                        (inputObject is null || inputObject is string path && string.IsNullOrWhiteSpace(path)))
                        inputObject = input.IsConnected ? "" : null;
                    if (inputObject is not null)
                    {
                        if (!parameterInfo.ParameterType.IsInstanceOfType(inputObject)) return false;
                        list.Add(inputObject);
                    }
                    else if (parameterInfo.HasDefaultValue)
                        list.Add(parameterInfo.DefaultValue);
                    else if (input.InputObject.IsSelf &&
                             (!parameterInfo.ParameterType.IsValueType ||
                              Nullable.GetUnderlyingType(parameterInfo.ParameterType) is not null))
                        list.Add(null);
                    else
                        return false;
                }

                object? target = null;
                if (!method.IsStatic)
                {
                    if (method.DeclaringType is not { } owner) throw new InvalidOperationException(nameof(method.DeclaringType));
                    target = ScenarioMethod.ServiceProvider?.GetService(owner) ??
                        throw new InvalidOperationException($"未注册插件情景方法类型 {owner.FullName}");
                }
                var invoke = method.Invoke(target, list.ToArray());

                var hasReturnValue = ScenarioMethod.TryGetReturnValueType(
                    method.ReturnParameter.ParameterType, out var returnValueType);
                var result = invoke is null && !hasReturnValue
                    ? null
                    : await AwaitInvocationResultAsync(invoke).ConfigureAwait(false);

                if (hasReturnValue && returnValueType.GetCustomAttribute(typeof(AutoUnbox)) is not null)
                {
                    if (result is null)
                        return false;

                    foreach (var connectorItem in Output.Where(item =>
                                 !string.IsNullOrWhiteSpace(item.AutoUnboxPropertyName)))
                    {
                        var property = returnValueType.GetProperty(connectorItem.AutoUnboxPropertyName,
                            BindingFlags.Instance | BindingFlags.IgnoreCase |
                            BindingFlags.Public | BindingFlags.NonPublic);
                        if (property is null) return false;
                        connectorItem.HidePreview = property.GetCustomAttribute<System.ComponentModel.PasswordPropertyTextAttribute>()?.Password == true;
                        connectorItem.InputObject.Value = property.GetValue(result);
                    }
                }
                else if (hasReturnValue)
                {
                    if (Output.Count<ConnectorItem>() >= 2) Output[1].InputObject.Value = result;
                }

                break;
            }
            case ScenarioMethodType.TriggerContext:
                CustomScenario.PublishTriggerContext(this, inputValues);
                break;
            case ScenarioMethodType.Throw:
                throw new InvalidOperationException(Input[1].RuntimeValue is string { Length: > 0 } message ? message : Lang.Get(Title ?? ScenarioMethod.MethodTitle));
            case ScenarioMethodType.Return:
                (inputValues as ScenarioRunInputs)?.ReturnResult?.Invoke(Input[1].RuntimeValue as string ?? "");
                break;
            case ScenarioMethodType.Switch:
            {
                var selected = 0;
                for (var i = 2; i < Input.Count; i++)
                    if (Input[i].RuntimeValue is true) { selected = i - 1; break; }
                for (var i = 0; i < Output.Count; i++) Output[i].IsNotUsed = i != selected;
                break;
            }
            case ScenarioMethodType.Select:
                if (Input[1].RuntimeValue is not bool choose) return false;
                Output[1].InputObject.Value = Input[choose ? 2 : 3].RuntimeValue;
                break;
            case ScenarioMethodType.CreateList:
            case ScenarioMethodType.Concat:
            {
                var items = Input.Skip(2).Select(p => p.RuntimeValue as string ?? "");
                Output[1].InputObject.Value = ScenarioMethod.Type == ScenarioMethodType.Concat ? string.Concat(items) : items.ToArray();
                break;
            }
            case ScenarioMethodType.ListCount:
            case ScenarioMethodType.ListAt:
            {
                if (Input[1].RuntimeValue is not System.Collections.IEnumerable items || items is string) return false;
                if (ScenarioMethod.Type == ScenarioMethodType.ListCount)
                    Output[1].InputObject.Value = items is System.Collections.ICollection list ? list.Count : items.Cast<object>().Count();
                else
                {
                    var index = (int)Input[2].RuntimeValue!;
                    Output[1].InputObject.Value = items is System.Collections.IList indexed ? indexed[index] : items.Cast<object>().ElementAt(index);
                }
                break;
            }
            case ScenarioMethodType.Expression:
                Output[1].InputObject.Value = ScenarioExpression.Evaluate((string)Input[1].RuntimeValue!,
                    Input[2].RuntimeValue, Input[3].RuntimeValue);
                break;
            case ScenarioMethodType.IntegerMath:
            case ScenarioMethodType.IntegerCompare:
            {
                if (Input[1].RuntimeValue is not BigInteger left || Input[3].RuntimeValue is not BigInteger right) return false;
                var op = (Input[2].RuntimeValue as string)?.Trim();
                Output[1].InputObject.Value = ScenarioMethod.Type == ScenarioMethodType.IntegerMath ? op switch
                {
                    "+" => left + right, "-" => left - right, "*" => left * right, "/" => left / right, "%" => left % right,
                    "min" => BigInteger.Min(left, right), "max" => BigInteger.Max(left, right),
                    _ => throw new ArgumentException(Lang.Get("lang.kitopia.flow.invalidOperator"))
                } : op switch
                {
                    "=" or "==" => left == right, "!=" => left != right, ">" => left > right, "<" => left < right,
                    ">=" => left >= right, "<=" => left <= right,
                    _ => throw new ArgumentException(Lang.Get("lang.kitopia.flow.invalidOperator"))
                };
                break;
            }
            case ScenarioMethodType.ListAppend:
            case ScenarioMethodType.ListMerge:
            case ScenarioMethodType.ListDistinct:
            case ScenarioMethodType.ListContains:
            {
                var source = Input[1].RuntimeValue;
                if (source == null && !Input[1].IsConnected && ScenarioMethod.Type == ScenarioMethodType.ListAppend)
                    source = Array.Empty<object>();
                if (source is not System.Collections.IEnumerable items || ScenarioData.ElementType(source.GetType()) is not { } element) return false;
                var sequence = items.Cast<object?>();
                if (ScenarioMethod.Type == ScenarioMethodType.ListContains)
                {
                    Output[1].InputObject.Value = sequence.Any(value =>
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        return Equals(value, Input[2].RuntimeValue);
                    });
                    break;
                }
                if (ScenarioMethod.Type == ScenarioMethodType.ListMerge)
                {
                    if (Input[2].RuntimeValue is not System.Collections.IEnumerable other || ScenarioData.ElementType(other.GetType()) is not { } otherElement)
                        return false;
                    if (element != otherElement) element = null;
                    sequence = sequence.Concat(other.Cast<object?>());
                }
                else if (ScenarioMethod.Type == ScenarioMethodType.ListAppend) sequence = sequence.Append(Input[2].RuntimeValue);
                var valuesList = new List<object?>();
                HashSet<object?>? seen = ScenarioMethod.Type == ScenarioMethodType.ListDistinct ? [] : null;
                foreach (var value in sequence)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (seen == null || seen.Add(value)) valuesList.Add(value);
                }
                Output[1].InputObject.Value = ScenarioData.ToArray(valuesList,
                    ScenarioMethod.Type == ScenarioMethodType.ListAppend ? null : element);
                break;
            }
            case ScenarioMethodType.DictionaryPair:
                if (Input[1].RuntimeValue is not string key || string.IsNullOrWhiteSpace(key)) return false;
                Output[1].InputObject.Value = new Dictionary<string, object?>(StringComparer.Ordinal) { [key] = Input[2].RuntimeValue };
                break;
            case ScenarioMethodType.DictionaryGet:
            case ScenarioMethodType.Record:
            {
                if (Input[1].RuntimeValue is not Dictionary<string, object?> dictionary || Input[2].RuntimeValue is not string field)
                    return false;
                if (ScenarioMethod.Type == ScenarioMethodType.Record)
                    Output[1].InputObject.Value = ScenarioData.Record(dictionary, field);
                else
                {
                    Output[2].InputObject.Value = dictionary.TryGetValue(field, out var value);
                    Output[1].InputObject.Value = ScenarioData.Read(value);
                }
                break;
            }
            case ScenarioMethodType.Increment:
            case ScenarioMethodType.Decrement:
            case ScenarioMethodType.IsZero:
            {
                if (Input[1].RuntimeValue is not BigInteger value) return false;
                Output[1].InputObject.Value = ScenarioMethod.Type switch
                {
                    ScenarioMethodType.Increment => value + BigInteger.One,
                    ScenarioMethodType.Decrement => value - BigInteger.One,
                    _ => value.IsZero
                };
                break;
            }
            case ScenarioMethodType.ReadValue:
            case ScenarioMethodType.StoreValue:
            case ScenarioMethodType.DeleteValue:
                await AccessStoredValueAsync(ScenarioMethod.Type, (ScenarioRunInputs)inputValues, cancellationToken).ConfigureAwait(false);
                break;
            case ScenarioMethodType.Function:
            case ScenarioMethodType.FunctionReturn:
            case ScenarioMethodType.Call:
            case ScenarioMethodType.ParallelCall:
            case ScenarioMethodType.Map:
            case ScenarioMethodType.While:
            case ScenarioMethodType.WaitUntil:
            case ScenarioMethodType.Repeat:
            case ScenarioMethodType.Try:
            case ScenarioMethodType.ForEach:
                // Only the graph executor can enter an iteration scope.
                throw new InvalidOperationException(Lang.Get("lang.kitopia.nodes.for_each.scope"));
            case ScenarioMethodType.Collect:
                if (Input[2].RuntimeValue is not bool keep || keep && Input[1].RuntimeValue is not string)
                    return false;
                break;
            case ScenarioMethodType.OneToTwo:
            {
                Output[0].InputObject.Value = "流1";
                Output[1].InputObject.Value = "流2";
                break;
            }
            case ScenarioMethodType.OneToMany:
            {
                for (var i = 0; i < Output.Count; i++) Output[i].InputObject.Value = $"流{i + 1}";

                break;
            }
            case ScenarioMethodType.Equal:
            {
                Output[0].InputObject.Value = Equals(Input[1].RuntimeValue, Input[2].RuntimeValue);

                break;
            }
            case ScenarioMethodType.VariableSet:
            case ScenarioMethodType.VariableGet:
            case ScenarioMethodType.TempVariableSet:
            case ScenarioMethodType.TempVariableGet:
            case ScenarioMethodType.InputVariableGet:
            {
                var (variable, error) = ResolveVariable(values, tempValues, inputValues);
                if (error != null)
                {
                    RunError = DeclarationMessage(error);
                    return false;
                }
                if (ScenarioMethod.Type is ScenarioMethodType.VariableSet or ScenarioMethodType.TempVariableSet)
                {
                    var value = Input[1].RuntimeValue;
                    // A dynamic function or collection output must not corrupt a persisted variable.
                    if (ScenarioMethod.Type == ScenarioMethodType.VariableSet &&
                        (value == null ? variable!.SerializeType.IsValueType : !variable!.SerializeType.IsInstanceOfType(value))) return false;
                    variable!.Value = value;
                }
                else Output[1].InputObject.Value = variable!.Value;
                break;
            }
            case ScenarioMethodType.Condition:
            {
                if (Input[1].RuntimeValue is not bool condition) return false;
                Output[0].IsNotUsed = !condition;
                Output[0].InputObject.Value = condition ? "当前流" : "未使用的流";
                Output[1].IsNotUsed = condition;
                Output[1].InputObject.Value = condition ? "未使用的流" : "当前流";

                break;
            }
            case ScenarioMethodType.OpenRunLocalProject:
            {
                if (Input[1].RuntimeValue is not string itemKey) return false;
                var search = ServiceManager.RequiredServices.GetRequiredService<ISearchItemTool>();
                if (Input.Count >= 3)
                {
                    List<object> parameterList = new();
                    for (var index = 2; index < Input.Count; index++)
                        parameterList.Add(Input[index].RuntimeValue!);

                    search.OpenSearchItemByOnlyKey(itemKey, parameterList.ToArray());
                }
                else
                {
                    search.OpenSearchItemByOnlyKey(itemKey);
                }

                break;
            }
            case ScenarioMethodType.Default:
            {
                if (Input.Count == 0)
                {
                    foreach (var port in Output)
                    {
                        if ((port.BindingName ?? port.EntrySource) is not { } name || !inputValues.TryGetValue(name, out var entry)) continue;
                        if (port.EntrySource is null) port.InputObject.Value = entry.Value;
                        else port.InputObject.Value = entry.Value switch
                        {
                            ScreenCaptureResult image when port.InputObject.SerializeType == typeof(nint) => image.Info.WindowInfo?.Hwnd,
                            ScreenCaptureResult image => image.Info,
                            InputData[] items when port.InputObject.SerializeType == typeof(ScreenCaptureResult) =>
                                items.FirstOrDefault(item => item.InputType == InputType.图像 && item.Data is OpenCvSharp.Mat)?.Data is OpenCvSharp.Mat mat
                                    ? new ScreenCaptureResult { Source = mat } : null,
                            InputData[] items => items.Where(item => item.InputType is InputType.文件 or InputType.目录)
                                .Select(item => item.Data).OfType<string>().ToArray(),
                            IReadOnlyList<string> files when files.Count > 0 => Path.GetDirectoryName(files[0]),
                            _ => null
                        };
                    }
                    break;
                }

                var connectorItem =
                    Input.FirstOrDefault(e => e.InputObject.ShowType != typeof(NodeConnectorClass));
                if (connectorItem == null) break;

                foreach (var item in Output) item.InputObject.Value = connectorItem.RuntimeValue;

                break;
            }
        }

        foreach (var port in Input)
            if (!port.IsConnected && port.InputObject.IsSelf) port.Preview = ScenarioPreview.Create(port.RuntimeValue);

        PublishOutputs(Output, targets, start);
        return true;
    }

    internal void PublishOutputs(IEnumerable<ConnectorItem> outputs, ILookup<ConnectorItem, ConnectorItem> targets,
        long? started = null)
    {
        // Capture a bounded snapshot while the source is alive; downstream previews share it.
        foreach (var output in outputs)
        {
            if (output.InputObject.ShowType == typeof(NodeConnectorClass)) continue;
            output.Preview = output.HidePreview ? null : ScenarioPreview.Create(output.InputObject.Value);
            foreach (var target in targets[output])
                target.Receive(output.InputObject.Value, output.Preview);
        }
        if (started is null) return;
        OnPropertyChanged(nameof(Preview));
        InvokeTime = Stopwatch.GetElapsedTime(started.Value);
    }

    private static IReadOnlyDictionary<string, object?> ParseActionInputs(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new JsonException("情景动作输入必须是 JSON 对象。");

        return document.RootElement.EnumerateObject().ToDictionary(
            property => property.Name,
            property => (object?)property.Value.Clone(),
            StringComparer.Ordinal);
    }

    private static object? ConvertActionInput(JsonElement value, ActionInputType? inputType,
        ICollection<OpenCvSharp.Mat> ownedImages)
    {
        return inputType switch
        {
            ActionInputType.Text => value.GetString(),
            ActionInputType.Files => value.Deserialize<string[]>(),
            ActionInputType.Image => DecodeImage(value, ownedImages),
            ActionInputType.Window => new IntPtr(value.GetInt64()),
            ActionInputType.SearchItem => value.Deserialize<SearchViewItem>(),
            ActionInputType.ScreenCapture => value.Deserialize<ScreenCaptureResult>(new JsonSerializerOptions
            {
                IncludeFields = true
            }),
            _ => ConvertJsonValue(value)
        };
    }

    private static OpenCvSharp.Mat DecodeImage(JsonElement value, ICollection<OpenCvSharp.Mat> ownedImages)
    {
        var bytes = value.ValueKind == JsonValueKind.String
            ? value.GetBytesFromBase64()
            : value.Deserialize<byte[]>() ?? throw new JsonException("情景图片输入不能为空。");
        var image = OpenCvSharp.Cv2.ImDecode(bytes, OpenCvSharp.ImreadModes.Unchanged);
        if (image.Empty())
        {
            image.Dispose();
            throw new JsonException("情景图片输入不是有效图像。");
        }
        ownedImages.Add(image);
        return image;
    }

    internal static object? ConvertJsonValue(JsonElement value)
    {
        return value.ValueKind switch
        {
            JsonValueKind.Object => value.EnumerateObject().ToDictionary(property => property.Name,
                property => ConvertJsonValue(property.Value), StringComparer.Ordinal),
            JsonValueKind.Array => value.EnumerateArray().Select(ConvertJsonValue).ToArray(),
            JsonValueKind.String => value.GetString(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number when value.TryGetInt32(out var intValue) => intValue,
            JsonValueKind.Number when value.TryGetInt64(out var longValue) => longValue,
            JsonValueKind.Number => value.GetDouble(),
            JsonValueKind.Null => null,
            _ => throw new JsonException("情景动作输入包含不支持的 JSON 值。")
        };
    }

    private static async ValueTask<object?> AwaitInvocationResultAsync(object? invocationResult)
    {
        if (invocationResult is null)
            return null;

        if (invocationResult is Task task)
        {
            await task.ConfigureAwait(false);
            return GetTaskResult(task);
        }

        if (invocationResult is ValueTask valueTask)
        {
            await valueTask.ConfigureAwait(false);
            return null;
        }

        var invocationType = invocationResult.GetType();
        if (invocationType.IsGenericType &&
            invocationType.GetGenericTypeDefinition() == typeof(ValueTask<>))
        {
            var asTask = (Task)invocationType.GetMethod(nameof(ValueTask<int>.AsTask))!
                .Invoke(invocationResult, null)!;
            await asTask.ConfigureAwait(false);
            return GetTaskResult(asTask);
        }

        return invocationResult;
    }

    private static object? GetTaskResult(Task task)
    {
        return task.GetType().GetProperty("Result", BindingFlags.Instance | BindingFlags.Public)?.GetValue(task);
    }

    public override ScenarioNodeBase Copy()
    {
        var item = new ScenarioMethodNode
        {
            Title = Title,
            ScenarioMethod = ScenarioMethod,
            ShowAdvanced = ShowAdvanced,
            PinPreview = PinPreview,
            Location = new Point(Location.X, Location.Y)
        };

        ObservableCollection<ConnectorItem> input = new();
        foreach (var connectorItem in Input)
            input.Add(new ConnectorItem
            {
                Anchor = new Point(connectorItem.Anchor.X, connectorItem.Anchor.Y),
                Source = item,
                Title = connectorItem.Title,
                BindingName = connectorItem.BindingName,
                IsOptional = connectorItem.IsOptional,
                IsAdvanced = connectorItem.IsAdvanced,
                InputObject = new CustomScenarioValue
                {
                    ShowType = connectorItem.InputObject.ShowType,
                    SerializeType = connectorItem.InputObject.SerializeType,
                    Value = connectorItem.InputObject.IsSelf ? connectorItem.InputObject.Value : null,
                    IsSelf = connectorItem.InputObject.IsSelf
                },
                AutoUnboxIndex = connectorItem.AutoUnboxIndex,
                AutoUnboxPropertyName = connectorItem.AutoUnboxPropertyName,
                OnlySelfInput = connectorItem.OnlySelfInput,
                ConnectorType = connectorItem.ConnectorType,
                IsPluginInputConnector = connectorItem.IsPluginInputConnector
            });

        foreach (var connector in input.Where(connector => connector.IsPluginInputConnector))
            item.ConnectorInit(connector);

        ObservableCollection<ConnectorItem> output = new();
        foreach (var connectorItem in Output)
        {
            var connectorItem1 = new ConnectorItem
            {
                Anchor = new Point(connectorItem.Anchor.X, connectorItem.Anchor.Y),
                Source = item,
                Title = connectorItem.Title,
                BindingName = connectorItem.BindingName,
                EntrySource = connectorItem.EntrySource,
                IsAdvanced = connectorItem.IsAdvanced,
                InputObject = new CustomScenarioValue
                {
                    ShowType = connectorItem.InputObject.ShowType,
                    SerializeType = connectorItem.InputObject.SerializeType
                },

                AutoUnboxIndex = connectorItem.AutoUnboxIndex,
                AutoUnboxPropertyName = connectorItem.AutoUnboxPropertyName,
                ConnectorType = connectorItem.ConnectorType
            };
            output.Add(connectorItem1);
        }

        item.Input = input;
        item.Output = output;
        return item;
    }

    internal string? ProgrammingInputError()
    {
        switch (ScenarioMethod?.Type)
        {
            case ScenarioMethodType.Expression:
                if (ScenarioExpression.Infer(Input[1].RuntimeValue as string ?? "") == null) return "invalidExpression";
                break;
            case ScenarioMethodType.Record:
                try { ScenarioData.Schema(Input[2].RuntimeValue as string ?? ""); }
                catch (FormatException) { return "invalidSchema"; }
                break;
        }
        return null;
    }

    public override IEnumerable<ScenarioNodeBase> GetForwardNodes(
        ObservableCollection<ConnectionItem> connections)
    {
        foreach (var connectorItem in Output)
        foreach (var sourceSource in connectorItem.GetSourceOrNextPointItems(connections, false))
            yield return sourceSource;
    }

    public override IEnumerable<ScenarioNodeBase> GetBackwardNodes(
        ObservableCollection<ConnectionItem> connections)
    {
        foreach (var connectorItem in Input)
        foreach (var sourceSource in connectorItem.GetSourceOrNextPointItems(connections, true))
            yield return sourceSource;
    }

    public override bool InputDataIsEnough(ObservableCollection<ConnectionItem> connections) => CheckInputs(connections, null);

    internal bool CheckInputs(ObservableCollection<ConnectionItem> connections, ILookup<ConnectorItem, ConnectorItem>? sources)
    {
        RunError = null;
        if (ProgrammingInputError() is { } error)
        {
            RunError = Lang.Get("lang.kitopia.flow." + error);
            return false;
        }
        foreach (var connectorItem in Input)
        {
            var source = connectorItem.IsConnected
                ? (sources?[connectorItem] ?? connectorItem.GetSourceOrNextConnectorItems(connections, true)).FirstOrDefault() : null;
            if (connectorItem.IsMissingInput(source, connections, sources))
            {
                var key = !connectorItem.InputObject.IsSelf && source is null ? "lang.kitopia.nodes.missing" : "lang.kitopia.nodes.missing_value";
                RunError = Lang.Format(key, Lang.Get(connectorItem.Title ?? connectorItem.BindingName ?? ""));
                return false;
            }
            if (connectorItem.InputObject.SerializeType == typeof(NodeConnectorClass))
                connectorItem.IsNotUsed = !connectorItem.IsConnected;
        }

        return true;
    }

    public override bool IsUsed(ObservableCollection<ConnectionItem> connections)
    {
        var isNotUsed = Input.All<ConnectorItem>(connectorItem => !connectorItem.IsConnected);

        if (Output.Any<ConnectorItem>(connectorItem => connectorItem.IsConnected))
            isNotUsed = false;
        return !isNotUsed;
    }

    public override void ResetData()
    {
        RunError = null;
        InvokeTime = TimeSpan.Zero;
        foreach (var connectorItem in Output) {
            connectorItem.Preview = null;
            connectorItem.InputObject.Value = null;
            connectorItem.IsNotUsed = false;
        }

        foreach (var connectorItem in Input)
        {
            connectorItem.Preview = null;
            if (!connectorItem.InputObject.IsSelf || connectorItem.IsConnected) connectorItem.Receive(null);
        }
        OnPropertyChanged(nameof(Preview));

        Status = NodeStatus.Unverified;
    }

    public override void ConnectorInit()
    {
        foreach (var connectorItem in Input) ConnectorInit(connectorItem);

        foreach (var connectorItem in Output) ConnectorInit(connectorItem);
    }

    public void ConnectorInit(ConnectorItem connectorItem)
    {
        if (connectorItem.InputObject is null || connectorItem.InputObject.ShowType == typeof(NodeConnectorClass)) return;
        if (connectorItem.IsPluginInputConnector)
        {
            var services = ScenarioMethod?.ServiceProvider ?? throw new InvalidOperationException(nameof(ScenarioMethod.ServiceProvider));
            var connector = (INodeInputConnector)services.GetRequiredService(
                connectorItem.InputObject.ShowType);
            connector.Value = new ObservableValue
            {
                Value = new CustomScenarioValue
                {
                    SerializeType = connectorItem.InputObject.SerializeType,
                    ShowType = connectorItem.InputObject.ShowType,
                    Value = connectorItem.InputObject.Value
                }
            };
            connectorItem.PluginInputConnector = connector;
        }
    }

    public override bool IsUseThePlugin(string plugStr)
    {
        if (ScenarioMethod?.PluginInfo?.ToPlgString() == plugStr) return true;
        if (Input.Count == 0 && Output.Count == 0) return false;
        var pluginManger = ServiceManager.RequiredServices.GetRequiredService<IPluginManger>();
        return Input.Any<ConnectorItem>(e =>
                   pluginManger.IsTypeFromThePlugin(e.InputObject.ShowType, plugStr) ||
                   pluginManger.IsTypeFromThePlugin(e.InputObject.SerializeType, plugStr)) ||
               Output.Any<ConnectorItem>(e =>
                   pluginManger.IsTypeFromThePlugin(e.InputObject.ShowType, plugStr) ||
                   pluginManger.IsTypeFromThePlugin(e.InputObject.SerializeType, plugStr));
    }
}
