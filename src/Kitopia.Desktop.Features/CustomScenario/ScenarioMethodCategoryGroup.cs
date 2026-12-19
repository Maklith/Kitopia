using System.ComponentModel;
using System.Numerics;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.CustomScenario;
using PluginCore.CustomScenario.Attribute.Scenario;

namespace Kitopia.Desktop.Features.CustomScenario;

public class ScenarioMethodCategoryGroup : INotifyPropertyChanged
{
    public static ScenarioMethodCategoryGroup RootScenarioMethodCategoryGroup = GenBaseScenarioMethodCategoryGroup();

    private static ScenarioMethodCategoryGroup GenBaseScenarioMethodCategoryGroup()
    {
        var rootScenarioMethodCategoryGroup = new ScenarioMethodCategoryGroup();

        var scenarioMethodCategoryGroup = new ScenarioMethodCategoryGroup();
        rootScenarioMethodCategoryGroup.Childrens.Add("Kitopia", scenarioMethodCategoryGroup);
        scenarioMethodCategoryGroup.Name = "Kitopia";
        //基本数值类型
        var valueScenarioMethodCategoryGroup = new ScenarioMethodCategoryGroup();
        valueScenarioMethodCategoryGroup.Name = "基本数据类型";
        valueScenarioMethodCategoryGroup.DisplayName = "lang.kitopia.scenarios.base_types";
        scenarioMethodCategoryGroup.Childrens.Add("基本数据类型", valueScenarioMethodCategoryGroup);
        foreach (var (key, type) in CustomScenarioGlobe._baseType)
            AddConstant(key, type, type == typeof(string) ? "lang.kitopia.nodes.fixed_text" :
                type == typeof(int) ? "lang.kitopia.nodes.fixed_integer" :
                type == typeof(BigInteger) ? "lang.kitopia.nodes.fixed_big_integer" :
                type == typeof(double) ? "lang.kitopia.nodes.fixed_decimal" :
                type == typeof(bool) ? "lang.kitopia.nodes.fixed_boolean" : CustomScenarioGlobe.GetTypeNameKey(type.FullName!));

        AddConstant("filePath", typeof(string), "lang.kitopia.nodes.fixed_file", pathPicker: true);
        AddConstant("files", typeof(IReadOnlyList<string>), "lang.kitopia.nodes.fixed_files", pathPicker: true);
        AddConstant("directory", typeof(string), "lang.kitopia.nodes.fixed_folder", pathPicker: true);
        AddConstant("outputPath", typeof(string), "lang.kitopia.nodes.fixed_save_path", pathPicker: true);

        void AddConstant(string key, Type type, string title, bool pathPicker = false)
        {
            var node = new ScenarioMethodNode
            {
                ScenarioMethod = new ScenarioMethod(ScenarioMethodType.Default),
                Title = title
            };
            node.Input.Add(new ConnectorItem
            {
                Source = node, Title = title, BindingName = pathPicker ? key : null, OnlySelfInput = pathPicker,
                InputObject = new CustomScenarioValue
                {
                    SerializeType = type, IsSelf = true,
                    Value = type.IsValueType ? Activator.CreateInstance(type) :
                        pathPicker && type == typeof(string) ? "" : null
                }
            });
            node.Output.Add(new ConnectorItem
            {
                Source = node, Title = title, ConnectorType = ConnectorType.Output,
                InputObject = new CustomScenarioValue { SerializeType = type }
            });
            valueScenarioMethodCategoryGroup.Methods.Add(key, node);
        }

        //节点控制
        var controlScenarioMethodCategoryGroup = new ScenarioMethodCategoryGroup();
        scenarioMethodCategoryGroup.Childrens.Add("节点控制", controlScenarioMethodCategoryGroup);
        controlScenarioMethodCategoryGroup.Name = "节点控制";
        controlScenarioMethodCategoryGroup.DisplayName = "lang.kitopia.scenarios.node_controls";

        var scenarioMethodNode1 = new ScenarioMethod(ScenarioMethodType.Condition).GenerateNode();
        controlScenarioMethodCategoryGroup.Methods.Add("Condition", scenarioMethodNode1);

        var scenarioMethodNode2 = new ScenarioMethod(ScenarioMethodType.OneToTwo).GenerateNode();
        controlScenarioMethodCategoryGroup.Methods.Add("OneToTwo", scenarioMethodNode2);

        var scenarioMethodNode3 = new ScenarioMethod(ScenarioMethodType.OneToMany).GenerateNode();
        controlScenarioMethodCategoryGroup.Methods.Add("OneToMany", scenarioMethodNode3);

        var scenarioMethodNode4 = new ScenarioMethod(ScenarioMethodType.Equal).GenerateNode();
        controlScenarioMethodCategoryGroup.Methods.Add("Equal", scenarioMethodNode4);

        foreach (var type in Enum.GetValues<ScenarioMethodType>().Where(t => t >= ScenarioMethodType.ForEach))
            controlScenarioMethodCategoryGroup.Methods.Add(type.ToString(), new ScenarioMethod(type).GenerateNode());

        var scenarioMethodNode5 = new ScenarioMethod(ScenarioMethodType.OpenRunLocalProject).GenerateNode();
        controlScenarioMethodCategoryGroup.Methods.Add("OpenRunLocalProject", scenarioMethodNode5);

        return rootScenarioMethodCategoryGroup;
    }

    internal static ScenarioMethodCategoryGroup ForEditor(IActionRegistry? registry, CustomScenario current)
    {
        var root = new ScenarioMethodCategoryGroup();
        void AddMethods(ScenarioMethodCategoryGroup source)
        {
            foreach (var (key, method) in source.Methods)
            {
                var category = ScenarioNodePresentation.IsLegacy(method) ? "lang.kitopia.nodes.compatibility" :
                    method.ScenarioMethod?.Method?.GetCustomAttributes(typeof(CategoryAttribute), false)
                        .OfType<CategoryAttribute>().FirstOrDefault()?.Category ?? source.DisplayName ?? source.Name ?? "Kitopia";
                if (!root.Childrens.TryGetValue(category, out var group))
                    root.Childrens[category] = group = new ScenarioMethodCategoryGroup { Name = category, Parent = root };
                group.Methods[$"{method.ScenarioMethod?.PluginInfo}:{key}"] = method;
            }
            foreach (var child in source.Childrens.Values) AddMethods(child);
        }
        AddMethods(RootScenarioMethodCategoryGroup);
        if (ServiceManager.Services?.GetService<IServiceProviderIsService>()?.IsService(typeof(DeviceScenarioNodes)) == true)
        {
            const string devices = "lang.kitopia.nodes.device.category";
            if (!root.Childrens.TryGetValue(devices, out var deviceGroup))
                root.Childrens[devices] = deviceGroup = new ScenarioMethodCategoryGroup { Name = devices, Parent = root };
            foreach (var method in DeviceScenarioNodes.CreateMethods(ServiceManager.Services))
                deviceGroup.Methods[method.MethodId!] = method.GenerateNode();
        }
        if (ServiceManager.Services?.GetService<IServiceProviderIsService>()?.IsService(typeof(HostScenarioNodes)) == true)
        {
            const string host = "lang.kitopia.nodes.host.category";
            if (!root.Childrens.TryGetValue(host, out var hostGroup))
                root.Childrens[host] = hostGroup = new ScenarioMethodCategoryGroup { Name = host, Parent = root };
            foreach (var method in DeviceScenarioNodes.CreateMethods(ServiceManager.Services, typeof(HostScenarioNodes)))
                hostGroup.Methods[method.MethodId!] = method.GenerateNode();
        }
        if (registry is null) return root;
        foreach (var action in registry.GetActions(ActionSurface.Scenario))
        {
            var definition = action.Definition;
            if (definition.Id == current.Definition.Id) continue;
            var category = ScenarioNodePresentation.Navigation.ContainsKey(definition.Id) ||
                definition.Id is "kitopia/screenshot" or "kitopia/window-topmost" or "kitopia/file-locksmith" or
                    "kitopia/lan-file-share" or "kitopia/mouse-quick"
                ? "lang.kitopia.nodes.feature_entries"
                : string.IsNullOrWhiteSpace(definition.Category) ? "Kitopia" : definition.Category;
            if (!root.Childrens.TryGetValue(category, out var group))
                root.Childrens[category] = group = new ScenarioMethodCategoryGroup { Name = category, Parent = root };
            group.Methods[definition.Id] = ScenarioMethod.CreateActionNode(action);
        }
        return root;
    }

    public static ScenarioMethodCategoryGroup GetScenarioMethodCategoryGroupByAttribute(
        ScenarioMethodCategoryAttribute attribute, ScenarioMethodCategoryGroup? scenarioMethodCategoryGroup = null)
    {
        var strings = attribute.Name.Split("/");
        var nowScenarioMethodCategoryGroup = attribute.IsMixinOrTopCategory
            ? RootScenarioMethodCategoryGroup
            : scenarioMethodCategoryGroup ?? RootScenarioMethodCategoryGroup;
        for (var index = 0; index < strings.Length; index++)
        {
            var se = strings[index];
            if (nowScenarioMethodCategoryGroup.Childrens.ContainsKey(se))
            {
                nowScenarioMethodCategoryGroup = nowScenarioMethodCategoryGroup.Childrens[se];
            }
            else
            {
                var newScenarioMethodCategoryGroup = new ScenarioMethodCategoryGroup
                {
                    Name = se,
                    Parent = nowScenarioMethodCategoryGroup
                };
                nowScenarioMethodCategoryGroup.Childrens.Add(se, newScenarioMethodCategoryGroup);
                nowScenarioMethodCategoryGroup = newScenarioMethodCategoryGroup;
                if (index == strings.Length - 1) nowScenarioMethodCategoryGroup.DisplayName = attribute.DisplayName ?? attribute.Name;
            }
        }

        return nowScenarioMethodCategoryGroup;
    }

    public List<MixinInfo> MixinInfos = new();
    public ScenarioMethodCategoryGroup? Parent { get; set; }
    public string Name { get; set; }

    public string? DisplayName { get; set; }

    //
    public Dictionary<string, ScenarioMethodCategoryGroup> Childrens { get; set; } = new();
    public Dictionary<string, ScenarioMethodNode> Methods { get; set; } = new();

    public ScenarioMethodCategoryGroup? GetParent()
    {
        return Parent;
    }

    public ScenarioMethodCategoryGroup GetRoot()
    {
        return Parent?.GetRoot() ?? this;
    }


    public void RemoveMethodsByPluginName(string pluginName)
    {
        bool RemoveFromGroup(ScenarioMethodCategoryGroup group)
        {
            var removed = false;
            foreach (var (key, node) in group.Methods.ToArray())
                if (node.ScenarioMethod.PluginInfo?.ToPlgString() == pluginName)
                    removed |= group.Methods.Remove(key);

            foreach (var (key, child) in group.Childrens.ToArray())
            {
                if (!RemoveFromGroup(child)) continue;
                removed = true;
                if (child.Methods.Count == 0 && child.Childrens.Count == 0)
                    group.Childrens.Remove(key);
            }

            return removed;
        }

        if (RemoveFromGroup(this)) OnPropertyChanged(nameof(ScenarioMethodCategoryGroup));
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public virtual void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    protected bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }
}

/// 
/// <param name="Target">
/// 其他插件名称/分类1/.../方法绝对名称<see cref="ScenarioMethod.MethodAbsolutelyName"/>
/// </param>
/// 
public struct MixinInfo
{
    public string Source { get; set; }
    public string Target { get; set; }
}
