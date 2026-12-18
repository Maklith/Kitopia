using System.Text.RegularExpressions;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Features.CustomScenario.ViewModels.TaskEditor;
using Kitopia.Desktop.Features.Indexing;
using Kitopia.Feature.Localization;
using ModelContextProtocol;
using PluginCore;
using PluginCore.CustomScenario;
using PluginCore.SearchWindow.InputData;
using Scenario = Kitopia.Desktop.Features.CustomScenario.CustomScenario;

namespace Kitopia.Desktop.Features.Mcp;

// Resolve against the live editor palette. Never accept CLR types, method names or serialized nodes from clients.
internal sealed class ScenarioCatalog(IActionRegistry? registry, Scenario graph)
{
    private Dictionary<string, NodeSearchItemViewModel>? _items;

    private Dictionary<string, NodeSearchItemViewModel> Items
    {
        get
        {
            if (_items != null) return _items;
            var items = new Dictionary<string, NodeSearchItemViewModel>(StringComparer.Ordinal);
            foreach (var group in ScenarioMethodCategoryGroup.ForEditor(registry, graph).Childrens.Values)
            foreach (var node in group.Methods.Values)
            {
                // A registered scenario is itself an action. Do not leak local scenarios via unprivileged searches.
                if (node.ScenarioMethod.Type == ScenarioMethodType.Action && registry?.Find(node.ScenarioMethod.ValueName) is Scenario)
                    continue;
                var id = TypeId(node);
                items.TryAdd(id, new(node, Lang.Get(group.Name), null));
            }
            foreach (var (name, value) in graph.Values)
            {
                AddVariable(name, value, ScenarioMethodType.VariableGet);
                AddVariable(name, value, ScenarioMethodType.VariableSet);
            }
            foreach (var (name, value) in graph.TempValue)
            {
                AddVariable(name, value, ScenarioMethodType.TempVariableGet);
                AddVariable(name, value, ScenarioMethodType.TempVariableSet);
            }
            return _items = items;

            void AddVariable(string name, CustomScenarioValue value, ScenarioMethodType type)
            {
                var node = VariableNode(type, name, value);
                items.Add(TypeId(node), new(node, type.ToString(), null));
            }
        }
    }

    internal static string TypeId(ScenarioMethodNode node)
    {
        var method = node.ScenarioMethod;
        return method.Type switch
        {
            ScenarioMethodType.Action => "action:" + method.ValueName,
            ScenarioMethodType.PluginMethod => "plugin:" + (method.PluginInfo?.PluginBaseInfo.NameSign ?? "device") + ":" +
                (method.MethodId ?? method.MethodAbsolutelyName),
            ScenarioMethodType.VariableGet or ScenarioMethodType.VariableSet or ScenarioMethodType.TempVariableGet or
                ScenarioMethodType.TempVariableSet => $"{method.Type}:{method.ValueName}",
            ScenarioMethodType.Default when node.Input.Count != 0 => "constant:" +
                (node.Input[0].BindingName ?? node.Input[0].InputObject.SerializeType.Name),
            _ => "builtin:" + method.Type
        };
    }

    private NodeSearchItemViewModel Find(string id) => Items.TryGetValue(id, out var item) ? item :
        throw new McpException(id.StartsWith("Variable", StringComparison.Ordinal) || id.StartsWith("TempVariable", StringComparison.Ordinal)
            ? "UNKNOWN_NODE: declare the variable by name first; pass its draftId to scenario_nodes for " + id
            : "UNKNOWN_NODE: search the current catalog for " + id);

    private static ScenarioMethodNode VariableNode(ScenarioMethodType type, string name, CustomScenarioValue value) =>
        new ScenarioMethod(type) { ValueName = name, ValueDataType = value.SerializeType }.GenerateNode();

    internal ScenarioMethodNode Create(string id)
    {
        // A branch may declare a variable after the palette was built. Resolve from the live draft.
        var colon = id.IndexOf(':');
        if (colon > 0 && id[..colon] is "VariableGet" or "VariableSet" or "TempVariableGet" or "TempVariableSet")
        {
            var type = Enum.Parse<ScenarioMethodType>(id.AsSpan(0, colon));
            var values = type is ScenarioMethodType.TempVariableGet or ScenarioMethodType.TempVariableSet ? graph.TempValue : graph.Values;
            var name = id[(colon + 1)..];
            if (!values.TryGetValue(name, out var value)) throw new McpException("UNKNOWN_NODE: declare the variable first: " + id);
            return VariableNode(type, name, value);
        }
        return (ScenarioMethodNode)Find(id).Node.Copy();
    }

    internal void CheckAvailability()
    {
        foreach (var node in graph.Nodes.OfType<ScenarioMethodNode>())
        {
            var method = node.ScenarioMethod;
            if (method.Type == ScenarioMethodType.PluginMethod && Find(TypeId(node)).Node.ScenarioMethod.Method != method.Method)
                throw new McpException("STALE_PLUGIN: recreate the draft after plugin reload");
            if (method.Type == ScenarioMethodType.Action &&
                registry?.Find(method.ValueName)?.Definition.Surfaces.HasFlag(ActionSurface.Scenario) != true)
                throw new McpException("ACTION_UNAVAILABLE");
        }
    }

    internal static string TypeKey(Type type) => type == typeof(NodeConnectorClass) ? "flow" :
        type == typeof(IReadOnlyList<string>) ? "files" : type == typeof(string[]) ? "string[]" :
        type == typeof(ScreenCaptureResult) ? "capture" : type == typeof(nint) ? "window" :
        type == typeof(InputData[]) ? "inputs" : type.IsPrimitive || type == typeof(string) || type == typeof(object)
            ? type.Name.ToLowerInvariant() : type.IsGenericType
                ? $"{type.Name.Split('`')[0]}<{string.Join(',', type.GenericTypeArguments.Select(TypeKey))}>" : type.Name;

    private static string? NamingHint(ScenarioMethodNode node) =>
        node.ScenarioMethod.PluginInfo?.PluginBaseInfo.NameSign == "kitopiaex" &&
        node.ScenarioMethod.MethodId is "ffmpeg.compress_image" or "ffmpeg.compress_images" or "ffmpeg.compress_picture" &&
        node.Input.Any(p => p.BindingName == "outputNameFormat")
            ? "outputNameFormat: {name}_compressed by default; {name} keeps stem, {index:000} starts at 001, {width}x{height} after resize, {date:yyyyMMdd} local. Extension automatic; conflicts get _2, _3. Screenshots have temporary stems."
            : null;

    private static string Argument(ConnectorItem port) => ScenarioGraphEditing.Binding(port) ?? PortKey(port);

    private static string Signature(ScenarioMethodNode node)
    {
        static string PortsOf(IEnumerable<ConnectorItem> ports) => string.Join(',', ports
            .Where(p => p.InputObject.SerializeType != typeof(NodeConnectorClass))
            .Select(p => $"{Argument(p)}:{TypeKey(p.InputObject.SerializeType)}" +
                (p.ConnectorType == ConnectorType.Input && !p.IsRequiredInput ? "?" : "")));
        return PortsOf(node.Input) + " -> " + PortsOf(node.Output);
    }

    private static object? DefaultValue(ConnectorItem port) => port.InputObject.IsSelf ? port.InputObject.Value switch
    {
        Enum choice => choice.ToString(),
        string or bool or int or double => port.InputObject.Value,
        _ => null
    } : null;

    internal string Version()
    {
        var hash = new HashCode();
        foreach (var (id, item) in Items)
        {
            hash.Add(id);
            hash.Add(item.DisplayName);
            hash.Add(item.Detail);
            hash.Add(item.Node.ScenarioMethod.Method);
            foreach (var p in item.Node.Input.Concat(item.Node.Output))
            {
                hash.Add(p.BindingName);
                hash.Add(p.InputObject.SerializeType);
                hash.Add(p.InputObject.IsSelf);
                hash.Add(p.OnlySelfInput);
                hash.Add(p.IsOptional);
                hash.Add(p.IsRequiredInput);
                hash.Add(DefaultValue(p));
            }
        }
        return hash.ToHashCode().ToString("X8");
    }

    private static Dictionary<string, string> EntrySignatures()
    {
        var entries = new Dictionary<string, string>();
        foreach (var surface in Enum.GetValues<ActionSurface>().Where(s => s != ActionSurface.None))
        {
            using var model = ScenarioGraphEditing.Create();
            TaskEditorViewModel.AddEntryInputs(surface, model.InputValue, model.AutoCreatedInputNames);
            TaskEditorViewModel.SynchronizeEntryPorts(model, model.InputValue, model.AutoCreatedInputNames);
            entries[surface.ToString()] = Signature((ScenarioMethodNode)model.Nodes[0]);
        }
        return entries;
    }

    private bool SupportsNotEmpty => Items.ContainsKey("builtin:Condition") && Items.ContainsKey("plugin:kitopiaex:list.count") &&
        Items.ContainsKey("plugin:kitopiaex:math.compare");

    private const string ExplorerGuide = "Set entry=Explorer only; skip trigger lookup/config. files is the selection; directory comes from the first selection.";

    private string StepSyntax => "steps:[{id,use,args}] for linear flow or use:if. Use operations for constant nodes, loops and custom wiring. " +
        "args: $entry.port, $id (=$id.result), $id.port. Every input without ? is required. Only inputs marked ? may be omitted. " +
        "For required inputs supply a literal or wire an entry/step output. Ask the user for missing values, never invent paths. " +
        "path.move-many requires a nonblank directory. For per-run selection use interaction.pick-folder, interaction.pick-file, interaction.pick-files or interaction.pick-save-path. " +
        "Guard cancellation (text.is-blank or list count) before side effects. $$ escapes $. int32 -> double. " +
        "if args:{value:$bool,then:[steps],else:[steps]}; auto join. Export via type,thenResult:$a,elseResult:$b; locals stay inside." +
        $" Max if depth: {ScenarioStep.MaxConditionDepth}." +
        (SupportsNotEmpty
            ? " For lists replace value with condition:{notEmpty:$list}; $<ifId>_count available in both arms." : "");

    private static readonly Dictionary<string, string[]> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["builtin:ForEach"] = ["循环", "遍历", "逐个", "逐项", "loop", "for each"],
        ["builtin:Condition"] = ["判断", "条件分支", "if"],
        ["plugin:kitopiaex:list.count"] = ["数量", "长度", "计数", "列表长度", "count", "length"],
        ["plugin:kitopiaex:math.compare"] = ["大于", "小于", "比较", "数值比较", "greater than", "less than"],
        ["plugin:kitopiaex:path.combine"] = ["拼接", "路径拼接", "拼接路径", "子目录", "subfolder", "join path"],
        ["plugin:kitopiaex:path.directory"] = ["parent directory", "父目录", "所在目录", "get directory"],
        ["plugin:kitopiaex:path.move-new"] = ["move a file", "移动单个文件"],
        ["plugin:kitopiaex:text.concat"] = ["拼接", "文本拼接", "字符串拼接", "拼接文本"],
        ["plugin:kitopiaex:path.filter-images"] = ["图片", "筛选图片", "过滤图片", "图片筛选"],
        ["plugin:kitopiaex:ffmpeg.compress_images"] = ["压缩", "图片压缩", "压缩图片", "批量压缩", "无损压缩", "compress images"],
        ["plugin:kitopiaex:path.move-many"] = ["移动", "归档", "移动文件", "批量移动", "归档原图", "move", "move files", "archive"],
        ["constant:filePath"] = ["固定文件", "固定文件路径", "fixed file path"],
        ["constant:files"] = ["固定文件列表", "fixed file list"],
        ["constant:directory"] = ["固定目录", "固定文件夹", "fixed folder"],
        ["constant:outputPath"] = ["固定保存路径", "fixed save path"],
        ["plugin:kitopiaex:interaction.pick-file"] = ["选择文件", "选择单个文件", "select file", "pick file"],
        ["plugin:kitopiaex:interaction.pick-files"] = ["选择多个文件", "选择文件列表", "select files", "pick files"],
        ["plugin:kitopiaex:interaction.pick-folder"] = ["选择目录", "选择文件夹", "select folder", "pick folder"],
        ["plugin:kitopiaex:interaction.pick-save-path"] = ["选择保存位置", "选择保存路径", "choose save path"],
        ["plugin:kitopiaex:interaction.notify"] = ["通知", "提示", "toast"],
        ["plugin:kitopiaex:text.format"] = ["格式化", "文本格式化"],
        ["plugin:kitopiaex:math.format"] = ["格式化", "数字格式化"],
        ["plugin:kitopiaex:mouse.click"] = ["鼠标右键", "右键点击"]
    };

    // Match complete English words (move != remove), and overlapping Chinese pairs without a dictionary.
    private static readonly Regex Words = new(@"[a-zA-Z0-9]+|[\u3400-\u9fff]+", RegexOptions.NonBacktracking);

    private static IEnumerable<string> Tokens(string text)
    {
        // Keep folder distinct from file before splitting the remaining Chinese text into pairs.
        text = text.Replace("文件夹", " directory ").Replace("目录", " directory ")
            .Replace("新建", " create ").Replace("创建", " create ").Replace("获取", " get ")
            .Replace("提取", " get ").Replace("移动", " move ").Replace("路径", " path ");
        foreach (Match match in Words.Matches(text))
        {
            var word = match.Value.ToLowerInvariant();
            if (!char.IsAscii(word[0]) && word.Length > 2)
            {
                for (var i = 0; i < word.Length - 1; i++) yield return word.Substring(i, 2);
                continue;
            }
            yield return word switch
            {
                "folders" or "folder" or "directories" => "directory",
                "pictures" or "images" or "picture" => "image",
                "files" => "file",
                "paths" => "path",
                "lists" => "list",
                "videos" => "video",
                _ => word
            };
        }
    }

    internal object Capabilities(string? catalogVersion = null, bool compact = false)
    {
        var version = Version();
        var omitGuide = catalogVersion == version || compact && catalogVersion == null;
        return new { version, total = Items.Count, graph = new { cycles = false,
                conditional = Items.ContainsKey("builtin:Condition"), maxConditionDepth = ScenarioStep.MaxConditionDepth,
                fixedBranchMax = 10, // OneToMany output count, not the recipe nesting depth.
                forEach = Items.ContainsKey("builtin:ForEach"), collect = Items.ContainsKey("builtin:Collect"),
                collections = Items.Keys.Where(k => k is "builtin:ForEach" or "builtin:Collect" ||
                    k.EndsWith(":path.filter-images") || k.EndsWith(":path.move-many")) },
            variables = new[] { "string", "boolean", "int32", "double", "files", "string[]" }, entries = omitGuide ? null : EntrySignatures(),
            declarations = "add_variable needs name and type. In the same batch use VariableSet:name (value in), VariableGet:name (result out). Prefix Temp for temporary variables. Query ids with draftId.",
            explorer = ExplorerGuide,
            conversion = "assignable, int32 -> double, dynamic object checked at runtime", layout = "automatic on new drafts",
            steps = omitGuide ? null : StepSyntax };
    }

    internal object Check(string? fromType, string? toType)
    {
        Type Resolve(string? key)
        {
            if (string.IsNullOrWhiteSpace(key)) throw new McpException("Specify fromType and toType");
            var types = Items.Values.SelectMany(i => i.Node.Input.Concat(i.Node.Output)).Select(p => p.InputObject.SerializeType)
                .Concat([typeof(IReadOnlyList<string>), typeof(string[]), typeof(ScreenCaptureResult), typeof(nint), typeof(InputData[]), typeof(object)])
                .Where(t => TypeKey(t).Equals(key, StringComparison.OrdinalIgnoreCase)).Distinct().Take(2).ToArray();
            return types.Length == 1 ? types[0] : throw new McpException("UNKNOWN_OR_AMBIGUOUS_TYPE: " + key);
        }
        var source = Resolve(fromType);
        var target = Resolve(toType);
        return new { fromType, toType, compatible = ScenarioGraph.CanAssign(source, target), runtimeCheck = source == typeof(object) };
    }

    internal object Search(string query, ConnectorItem? port, int offset, int limit, string[]? queries = null,
        string? inputType = null, string? outputType = null, string? category = null, bool? batch = null, bool plan = false,
        string? catalogVersion = null, string[]? knownIds = null, bool? compact = null)
    {
        var maxTerms = plan ? 20 : 10;
        if (queries?.Length > maxTerms) throw new McpException($"Specify at most {maxTerms} search terms");
        var terms = (queries ?? []).Append(query).Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (plan && terms.Length is < 1 or > 20) throw new McpException("Plan requires 1-20 queries");
        if (knownIds?.Length > 256) throw new McpException("Specify at most 256 knownIds");
        if (terms.Any(t => t.Length > 256)) throw new McpException("Use up to 256 characters per search term");
        var words = terms.ToDictionary(t => t, t => Tokens(t).Distinct().ToArray());
        var entryByTerm = new Dictionary<string, string>();
        var refByTerm = new Dictionary<string, string>();
        foreach (var term in terms)
        {
            var tokens = words[term];
            var explorer = term is "右键" or "右键菜单" or "文件右键" || term.Contains("资源管理器") ||
                tokens.Contains("explorer") || tokens.Contains("context") && tokens.Contains("menu");
            // Only noun phrases denote inputs. Actions like “filter selected files” still need a node.
            (string? Surface, string? Port) input = term.ToLowerInvariant() switch
            {
                "当前目录" or "当前文件夹" or "选中文件所在目录" or "current directory" or "current folder" or
                    "explorer directory" or "$entry.directory" => ("Explorer", "directory"),
                "选中文件" or "选中的文件" or "已选文件" or "$entry.files" => ("Explorer", "files"),
                "搜索文本" or "search text input" or "$entry.text" => ("Search", "text"),
                "搜索输入项" or "$entry.inputs" => ("Search", "inputs"),
                "来源窗口" or "source window" or "$entry.sourcewindow" => ("QuickMenu", "sourceWindow"),
                "截图输入" or "capture input" or "$entry.capture" => ("ScreenCapture", "capture"),
                _ when tokens.Contains("selected") && tokens.Contains("file") &&
                    tokens.All(t => t is "selected" or "file" or "explorer" or "context" or "menu") => ("Explorer", "files"),
                _ => default
            };
            if (!explorer && input.Surface == null) continue;
            var shortId = "plugin:kitopiaex:" + term;
            if (Items.Keys.Any(id => id.Equals(term, StringComparison.OrdinalIgnoreCase) ||
                    id.Equals(shortId, StringComparison.OrdinalIgnoreCase))) continue;
            if (input.Surface != null)
            {
                entryByTerm[term] = input.Surface;
                refByTerm[term] = "$entry." + input.Port;
            }
            else if (explorer) entryByTerm[term] = "Explorer";
        }
        static bool Matches(IEnumerable<ConnectorItem> ports, string? type) => type == null ||
            ports.Any(p => TypeKey(p.InputObject.SerializeType).Equals(type, StringComparison.OrdinalIgnoreCase));
        // Build the searchable vocabulary at most once per node for a multi-task plan.
        var vocabulary = new Dictionary<string, Dictionary<string, int>>();
        IndexService.PinyinSearchItem<string>[]? names = null;
        var nameRanks = new Dictionary<string, Dictionary<string, int>>();
        int NameRank(string id, string term)
        {
            if (!nameRanks.TryGetValue(term, out var ranks))
            {
                names ??= IndexService.CreatePinyinSearchItems(Items.Keys.ToArray(), key => Items[key].DisplayName);
                var found = IndexService.SearchPinyinItems(names, term);
                nameRanks[term] = ranks = new(found.Count);
                for (var i = 0; i < found.Count; i++) ranks[found[i]] = 10000 + i;
            }
            return ranks.GetValueOrDefault(id, int.MaxValue);
        }
        int Rank(string id, NodeSearchItemViewModel item, string term)
        {
            const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
            if (id.Equals(term, comparison) || id.EndsWith(":" + term, comparison)) return -1;
            if (Aliases.TryGetValue(id, out var aliases) && aliases.Contains(term, StringComparer.OrdinalIgnoreCase)) return 0;
            if (item.DisplayName.Equals(term, comparison)) return 0;
            if (term.IndexOfAny(['.', ':', '_', '-']) >= 0 && !term.Contains(' '))
                return id.Contains(term, comparison) ? 1 : int.MaxValue;
            if (term.Length == 1 && !char.IsAscii(term[0]) && item.DisplayName.Contains(term, comparison)) return 1;
            var tokens = words[term];
            if (tokens.Length == 0) return int.MaxValue;
            // A bare noun asks for path operations, not every batch method with a paths parameter.
            if (tokens is ["path" or "directory"])
            {
                if (id == "plugin:kitopiaex:path.directory") return tokens[0] == "directory" ? 1 : 2;
                if (id == "plugin:kitopiaex:path.combine") return tokens[0] == "path" ? 1 : 2;
            }
            if (!vocabulary.TryGetValue(id, out var weights))
            {
                weights = new();
                vocabulary.Add(id, weights);
                void Add(string? text, int weight)
                {
                    if (string.IsNullOrEmpty(text)) return;
                    foreach (var token in Tokens(text)) weights.TryAdd(token, weight);
                }
                Add(id[(id.LastIndexOf(':') + 1)..], 8);
                Add(item.DisplayName, 8);
                if (aliases != null) foreach (var alias in aliases) Add(alias, 7);
                var ports = item.Node.Input.Concat(item.Node.Output);
                foreach (var p in ports) Add(p.BindingName, 4);
                foreach (var p in ports) Add(TypeKey(p.InputObject.SerializeType), 3);
                Add(item.Category, 2);
                Add(item.Detail, 1);
            }
            var hits = 0;
            var chinesePairs = 0;
            var score = 0;
            foreach (var token in tokens)
            {
                // Object-only hits must not propose unrelated actions (move file -> file locksmith).
                if (token is "move" or "create" or "compress" or "filter" && weights.GetValueOrDefault(token) < 7)
                    return int.MaxValue;
                if (weights.TryGetValue(token, out var weight))
                {
                    hits++;
                    if (weight >= 7 && !char.IsAscii(token[0])) chinesePairs++;
                    score += weight;
                }
            }
            if (hits * 2 < tokens.Length && chinesePairs < 2) return NameRank(id, term);
            // Favor coverage and strong fields. Prefer a collection operation when otherwise tied.
            return 10000 - (hits * 100 + score * 10) * 50 / tokens.Length -
                (item.Node.Input.Any(p => p.InputObject.SerializeType == typeof(IReadOnlyList<string>)) ? 1 : 0);
        }
        var results = Items.Where(p => category == null || p.Value.Category.Contains(category, StringComparison.OrdinalIgnoreCase) ||
                category == "filesystem" && p.Key.Contains(":path.", StringComparison.Ordinal))
            .Select(p => (p.Key, Rank: plan || terms.Length == 0 ? 0 : terms.Min(t => entryByTerm.ContainsKey(t) ? int.MaxValue : Rank(p.Key, p.Value, t)),
                Item: port == null ? p.Value : new NodeSearchItemViewModel(p.Value.Node, p.Value.Category, port)))
            .Where(p => p.Rank != int.MaxValue && (port == null || p.Item.Ports.Length > 0))
            .OrderBy(p => p.Rank).ThenBy(p => p.Item.MatchRank).ThenBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => new { id = p.Key, item = p.Item, batch = p.Item.Node.Input.Any(input =>
                input.InputObject.SerializeType != typeof(string) && typeof(System.Collections.IEnumerable).IsAssignableFrom(input.InputObject.SerializeType)) })
            .ToArray();
        var matches = results.Where(p => (batch == null || batch == p.batch) && Matches(p.item.Node.Input, inputType) &&
            Matches(p.item.Node.Output, outputType)).ToArray();
        if (plan)
        {
            // Rank each task independently so a broad keyword cannot crowd out the other tasks.
            var version = Version();
            var omitGuide = version == catalogVersion || compact == true && catalogVersion == null;
            var known = version == catalogVersion ? knownIds?.ToHashSet(StringComparer.Ordinal) : null;
            var picks = new Dictionary<string, object>();
            var includeExample = false;
            var selectedFiles = refByTerm.ContainsValue("$entry.files");
            string? naming = null;
            var byTerm = new Dictionary<string, string[]>();
            string Pick(string id, NodeSearchItemViewModel item)
            {
                const string prefix = "plugin:kitopiaex:";
                var use = id.StartsWith(prefix, StringComparison.Ordinal) && !id[prefix.Length..].Contains(":")
                    ? id[prefix.Length..] : id;
                if (picks.ContainsKey(use) || known?.Contains(use) == true || known?.Contains(id) == true) return use;
                includeExample |= id == "plugin:kitopiaex:ffmpeg.compress_images";
                naming ??= NamingHint(item.Node);
                var inputs = item.Node.Input;
                var required = inputs.Where(p => p.IsRequiredInput).Select(Argument).ToArray();
                var defaults = inputs.Where(p => !p.IsRequiredInput && DefaultValue(p) is not null and not string { Length: > 64 })
                    .ToDictionary(Argument, DefaultValue);
                var choices = inputs.Where(p => p.InputObject.SerializeType.IsEnum)
                    .ToDictionary(Argument, p => Enum.GetNames(p.InputObject.SerializeType));
                var literalOnly = inputs.Where(p => p.OnlySelfInput).Select(Argument).ToArray();
                var referenceOnly = inputs.Where(p => !p.InputObject.IsSelf && p.InputObject.SerializeType != typeof(NodeConnectorClass))
                    .Select(Argument).ToArray();
                var detail = item.Detail;
                picks.Add(use, new { name = item.DisplayName, signature = Signature(item.Node),
                    description = string.IsNullOrWhiteSpace(detail) || detail == item.DisplayName ? null :
                        detail.Length > 180 ? detail[..180] + "…" : detail,
                    choices = choices.Count > 0 ? choices : null, defaults = defaults.Count > 0 ? defaults : null,
                    required = required.Length > 0 ? required : null,
                    literalOnly = literalOnly.Length > 0 ? literalOnly : null,
                    referenceOnly = referenceOnly.Length > 0 ? referenceOnly : null });
                return use;
            }
            foreach (var term in terms)
            {
                if (entryByTerm.ContainsKey(term))
                {
                    byTerm[term] = [];
                    continue;
                }
                var candidates = matches.Select(p => (p.id, p.item, rank: Rank(p.id, p.item, term),
                        acceptsSelection: selectedFiles && Matches(p.item.Node.Input, "files")))
                    .Where(p => p.rank != int.MaxValue).OrderBy(p => p.rank).ThenByDescending(p => p.acceptsSelection)
                    .ThenBy(p => p.item.MatchRank)
                    .ThenByDescending(p => p.item.Primary)
                    .ThenBy(p => p.id, StringComparer.Ordinal).Take(2).ToArray();
                var uses = new List<string>();
                foreach (var (id, item, rank, acceptsSelection) in candidates)
                {
                    var best = candidates[0];
                    // A title/alias match (7+) outranks a port-only hit (4) by at least 3 x 500 per term.
                    if (rank > best.rank && (best.rank <= 0 || (rank - best.rank) * words[term].Length >= 1500)) break;
                    if (best.acceptsSelection && !acceptsSelection && rank >= 0) break;
                    uses.Add(Pick(id, item));
                }
                byTerm[term] = uses.ToArray();
            }
            var example = includeExample ? CompressionExample(Pick) : null;
            return new { catalogVersion = version, entries = omitGuide ? null : EntrySignatures(), steps = omitGuide ? null : StepSyntax,
                explorer = !omitGuide && entryByTerm.ContainsValue("Explorer") ? ExplorerGuide : null,
                entryByTerm = entryByTerm.Count == 0 ? null : entryByTerm, refByTerm = refByTerm.Count == 0 ? null : refByTerm,
                byTerm, nodes = picks, naming, example,
                hint = byTerm.Any(p => p.Value.Length == 0 && !entryByTerm.ContainsKey(p.Key))
                    ? "Retry unmatched tasks with shorter action + object phrases or inputType/outputType; avoid listing the palette." : null };
        }
        offset = Math.Max(0, offset);
        var requested = limit;
        limit = Math.Clamp(limit, 1, 30);
        var brief = compact ?? (terms.Length == 0 && port == null && category == null && batch == null && inputType == null && outputType == null);
        var page = matches.Skip(offset).Take(limit);
        // Keep examples out of general discovery and never suggest unavailable plugins.
        object? CompressionExample(Func<string, NodeSearchItemViewModel, string>? pick = null)
        {
            string[] dependencies = ["plugin:kitopiaex:path.filter-images", "plugin:kitopiaex:path.combine", "plugin:kitopiaex:path.move-many"];
            if (!dependencies.All(Items.ContainsKey)) return null;
            if (pick != null) foreach (var id in dependencies) pick(id, Items[id]);
            object filter = new { id = "images", use = "path.filter-images", args = new { paths = "$entry.files" } };
            object[] process = [
                new { id = "compress", use = "ffmpeg.compress_images", args = new { paths = "$images.result", format = "WebP", lossless = true, outputDirectory = "$entry.directory" } },
                new { id = "folder", use = "path.combine", args = new { directory = "$entry.directory", name = "原图" } },
                new { id = "archive", use = "path.move-many", args = new { paths = "$images.result", directory = "$folder.result" } }
            ];
            object[] steps;
            string empty;
            if (SupportsNotEmpty)
            {
                const string notify = "plugin:kitopiaex:interaction.notify";
                object[] otherwise = [];
                if (Items.TryGetValue(notify, out var notification))
                {
                    pick?.Invoke(notify, notification);
                    otherwise = [new { id = "empty", use = "interaction.notify", args = new { text = Lang.Get("lang.kitopia.mcp.no_images") } }];
                }
                steps = [filter, new { id = "selected", use = "if", args = new {
                    condition = new { notEmpty = "$images" }, then = process, @else = otherwise } }];
                empty = otherwise.Length > 0 ? "Notify if empty." : "Skip if empty.";
            }
            else
            {
                steps = [filter, .. process];
                empty = "Empty batches fail (notEmpty unavailable).";
            }
            return new
            {
                purpose = "Explorer: lossless WebP encodes converted pixels, not source bytes or metadata. No animation support; size may increase. " +
                    "Archive originals only after all copies succeed. Move creates the folder. " + empty,
                edit = new { entry = "Explorer", steps }
            };
        }
        return new { version = Version(), total = matches.Length, entryByTerm = entryByTerm.Count == 0 ? null : entryByTerm,
            refByTerm = refByTerm.Count == 0 ? null : refByTerm,
            naming = terms.Length > 0 ? page.Select(p => NamingHint(p.item.Node)).FirstOrDefault(hint => hint != null) : null,
            example = terms.Length > 0 && page.Any(p => p.id == "plugin:kitopiaex:ffmpeg.compress_images") ? CompressionExample() : null,
            offset, limit, hint = requested != limit ? "Page size is 1-30. Follow nextOffset; use mode=plan for tasks." : null,
            nextOffset = offset < matches.Length - limit ? offset + limit : (int?)null,
            matches = brief ? (object)page.Select(p => new { p.id, name = p.item.DisplayName }) : page.Select(p => new { p.id, name = p.item.DisplayName,
                category = p.item.Category, signature = Signature(p.item.Node), p.batch,
                compatible = port == null ? null : p.item.Ports.Select(PortKey) }),
            reason = matches.Length != 0 || entryByTerm.Count != 0 ? null : results.Length == 0 ? "NO_MATCH" : "NO_MATCHING_SIGNATURE",
            related = matches.Length != 0 ? null : results.Take(3).Select(p => new { p.id, signature = Signature(p.item.Node), p.batch }) };
    }

    internal object Describe(string[] ids)
    {
        if (ids.Length is < 1 or > 10) throw new McpException("Specify 1-10 node ids");
        return ids.Distinct(StringComparer.Ordinal).Select(id =>
        {
            var item = Find(id.Contains(':') ? id : "plugin:kitopiaex:" + id);
            return new { id, name = item.DisplayName, description = item.Detail, naming = NamingHint(item.Node), ports = Ports(item.Node, true) };
        }).ToArray();
    }

    internal static string PortKey(ConnectorItem port) => port.Source is not ScenarioMethodNode node ? "knot" :
        port.ConnectorType == ConnectorType.Output ? "o" + node.Output.IndexOf(port) : "i" + node.Input.IndexOf(port);

    internal static object Ports(ScenarioMethodNode node, bool defaults) => node.Input.Concat(node.Output).Select(p =>
    {
        var type = p.InputObject.SerializeType;
        return new
        {
            key = PortKey(p), name = Lang.Get(p.Title ?? ""), binding = ScenarioGraphEditing.Binding(p),
            type = TypeKey(type),
            required = p.IsRequiredInput ? true : (bool?)null,
            optional = p.ConnectorType == ConnectorType.Input && p.InputObject.SerializeType != typeof(NodeConnectorClass) && !p.IsRequiredInput
                ? true : (bool?)null, constant = p.InputObject.IsSelf ? true : (bool?)null,
            literalOnly = p.OnlySelfInput ? true : (bool?)null,
            choices = type.IsEnum ? Enum.GetNames(type) : null,
            value = defaults && !p.IsRequiredInput ? DefaultValue(p) : null
        };
    });
}
