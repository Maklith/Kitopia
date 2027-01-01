using System.Reflection;
using System.Reflection.Emit;
using Avalonia;
using CommunityToolkit.Mvvm.Messaging;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Features.CustomScenario.ViewModels.TaskEditor;
using Kitopia.Feature.Localization;
using PluginCore.CustomScenario;

namespace KitopiaTest.CustomScenario;

[TestClass]
[DoNotParallelize]
public sealed class ScenarioConnectionTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void PendingConnection_CustomEditor_UsesDataTypeInBothDragDirections(bool fromInput)
    {
        var editor = new TaskEditorViewModel();
        var output = CreateConnector(typeof(string), ConnectorType.Output);
        var input = CreateConnector(typeof(string), ConnectorType.Input, typeof(CustomEditor));
        var origin = fromInput ? input : output;
        var target = fromInput ? output : input;
        editor.PendingConnection.Start(origin);
        editor.PendingConnection.PreviewTarget = target;

        editor.PendingConnection.Finish(target);

        var connection = editor.Scenario.Connections.Single();
        Assert.AreSame(output, connection.Source);
        Assert.AreSame(input, connection.Target);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void PendingConnection_Inheritance_OnlyAllowsOutputAssignableToInput(bool fromInput)
    {
        var editor = new TaskEditorViewModel();
        var output = CreateConnector(typeof(DerivedValue), ConnectorType.Output);
        var input = CreateConnector(typeof(BaseValue), ConnectorType.Input);
        editor.PendingConnection.Start(fromInput ? input : output);
        editor.PendingConnection.Finish(fromInput ? output : input);
        Assert.HasCount(1, editor.Scenario.Connections);

        editor.Scenario.Connections.Clear();
        output.InputObject.SerializeType = typeof(BaseValue);
        input.InputObject.SerializeType = typeof(DerivedValue);
        editor.PendingConnection.PreviewTarget = fromInput ? output : input;
        editor.PendingConnection.Finish(fromInput ? output : input);
        Assert.IsEmpty(editor.Scenario.Connections);
    }

    [TestMethod]
    public void CanConnect_SameFullNameInDifferentAssemblies_RejectsDifferentTypes()
    {
        var first = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("ScenarioValueA"),
            AssemblyBuilderAccess.RunAndCollect).DefineDynamicModule("main")
            .DefineType("Plugin.Value", TypeAttributes.Public).CreateType()!;
        var second = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("ScenarioValueB"),
            AssemblyBuilderAccess.RunAndCollect).DefineDynamicModule("main")
            .DefineType("Plugin.Value", TypeAttributes.Public).CreateType()!;
        Assert.AreEqual(first.FullName, second.FullName);
        var output = CreateConnector(first, ConnectorType.Output);
        var input = CreateConnector(second, ConnectorType.Input);

        Assert.IsFalse(ScenarioGraph.CanConnect(output, input));
        Assert.IsFalse(ScenarioGraph.CanConnect(input, output));
    }

    [TestMethod]
    public void CanConnect_DynamicValues_DoesNotMixDataAndFlow()
    {
        var output = CreateConnector(typeof(object), ConnectorType.Output);
        var input = CreateConnector(typeof(int), ConnectorType.Input);
        Assert.IsTrue(ScenarioGraph.CanConnect(output, input));
        input.InputObject.SerializeType = typeof(NodeConnectorClass);
        Assert.IsFalse(ScenarioGraph.CanConnect(output, input));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void NodeSearch_CustomEditorAndInheritance_UsesDataTypeAndDirection(bool fromInput)
    {
        var previousRoot = ScenarioMethodCategoryGroup.RootScenarioMethodCategoryGroup;
        var root = new ScenarioMethodCategoryGroup();
        var output = CreateConnector(typeof(DerivedValue), ConnectorType.Output);
        var input = CreateConnector(typeof(BaseValue), ConnectorType.Input, typeof(CustomEditor));
        var candidate = (ScenarioMethodNode)(fromInput ? output.Source : input.Source);
        root.Methods.Add("candidate", candidate);
        ScenarioMethodCategoryGroup.RootScenarioMethodCategoryGroup = root;
        try
        {
            var search = new TaskNodeSearchViewModel(fromInput ? input : output, new TaskEditorViewModel(), new Point());
            Assert.AreSame(candidate, search.FilteredNodes.Single().Node);
        }
        finally
        {
            ScenarioMethodCategoryGroup.RootScenarioMethodCategoryGroup = previousRoot;
        }
    }

    [TestMethod]
    public void NodeSearch_SearchText_FiltersByPinyinAndAscii()
    {
        var previousRoot = ScenarioMethodCategoryGroup.RootScenarioMethodCategoryGroup;
        var root = new ScenarioMethodCategoryGroup();
        var sourceOutput = CreateConnector(typeof(string), ConnectorType.Output);

        ScenarioMethodNode CreateNode(string title, Type inputType)
        {
            var connector = CreateConnector(inputType, ConnectorType.Input);
            var node = (ScenarioMethodNode)connector.Source;
            node.Title = title;
            return node;
        }

        var openBrowser = CreateNode("打开浏览器", typeof(string));
        var closeWindow = CreateNode("关闭窗口", typeof(string));
        var httpRequest = CreateNode("HttpRequest", typeof(string));
        var incompatible = CreateNode("不可兼容节点", typeof(int));

        root.Methods.Add("open", openBrowser);
        root.Methods.Add("close", closeWindow);
        root.Methods.Add("http", httpRequest);
        root.Methods.Add("int", incompatible);
        ScenarioMethodCategoryGroup.RootScenarioMethodCategoryGroup = root;
        try
        {
            var search = new TaskNodeSearchViewModel(sourceOutput, new TaskEditorViewModel(), new Point());
            Assert.HasCount(3, search.FilteredNodes);

            search.SearchText = "dkllq";
            Assert.AreEqual("打开浏览器", search.FilteredNodes.Single().Title);

            search.SearchText = "dk llq";
            Assert.AreEqual("打开浏览器", search.FilteredNodes.Single().Title);

            search.SearchText = "http";
            Assert.AreEqual("HttpRequest", search.FilteredNodes.Single().Title);

            search.SearchText = string.Empty;
            Assert.HasCount(3, search.FilteredNodes);
        }
        finally
        {
            ScenarioMethodCategoryGroup.RootScenarioMethodCategoryGroup = previousRoot;
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Connect_DataInputAlreadyConnected_ReplacesSourceAndPreservesFanOut(bool fromInput)
    {
        var editor = new TaskEditorViewModel();
        var first = CreateConnector(typeof(string), ConnectorType.Output);
        var second = CreateConnector(typeof(string), ConnectorType.Output);
        var input = CreateConnector(typeof(string), ConnectorType.Input);
        var otherInput = CreateConnector(typeof(string), ConnectorType.Input);
        editor.Connect(first, input);
        editor.Connect(first, otherInput);

        editor.Connect(fromInput ? input : second, fromInput ? second : input);

        Assert.HasCount(2, editor.Scenario.Connections);
        Assert.AreSame(second, editor.Scenario.Connections.Single(edge => edge.Target == input).Source);
        Assert.AreSame(first, editor.Scenario.Connections.Single(edge => edge.Target == otherInput).Source);
        Assert.IsTrue(first.IsConnected);
        Assert.IsTrue(second.IsConnected);
        Assert.IsTrue(input.IsConnected);
    }

    [TestMethod]
    public void ConnectionEdits_RefreshRequiredInputWhileAnUnrelatedCollectorIsInvalid()
    {
        var editor = new TaskEditorViewModel();
        using var graph = editor.Graph;
        editor.InputValues.Add("flag", new CustomScenarioValue(typeof(bool), null!));
        var start = (ScenarioMethodNode)graph.Nodes[0];
        var branch = new ScenarioMethod(ScenarioMethodType.Condition).GenerateNode();
        var collector = new ScenarioMethod(ScenarioMethodType.Collect).GenerateNode();
        graph.Nodes.Add(branch);
        graph.Nodes.Add(collector);
        editor.Connect(start.Output[0], branch.Input[0]);
        Assert.AreEqual(NodeStatus.Error, branch.Status);
        Assert.IsFalse(graph.HasInit);

        var flag = start.Output.Single(port => port.BindingName == "flag");
        editor.Connect(flag, branch.Input[1]);
        Assert.AreEqual(NodeStatus.PreliminaryVerified, branch.Status);
        Assert.IsNotNull(graph.InitError);
        Assert.IsFalse(graph.HasInit);

        var previousLanguage = Lang.Current.Language;
        try
        {
            editor.DisconnectConnectorCommand.Execute(branch.Input[1]);
            Assert.AreEqual(NodeStatus.Error, branch.Status);
            Assert.IsNotNull(branch.RunError);
            Assert.IsFalse(graph.HasInit);

            Lang.Current.UseLanguage(previousLanguage == "en-US" ? "zh-CN" : "en-US");
            editor.Connect(flag, branch.Input[1]);
            Assert.AreEqual(NodeStatus.PreliminaryVerified, branch.Status);
            Assert.IsNull(branch.RunError);
            Assert.IsNotNull(graph.InitError);
            Assert.IsFalse(graph.HasInit);
        }
        finally
        {
            Lang.Current.UseLanguage(previousLanguage);
            editor.IsModified = false;
            WeakReferenceMessenger.Default.UnregisterAll(editor);
        }
    }

    [TestMethod]
    public void CycleChecks_IndexEdgesOnceAndFollowEveryBranch()
    {
        var split = new ScenarioMethod(ScenarioMethodType.OneToTwo).GenerateNode();
        var leaf = new ScenarioMethod(ScenarioMethodType.OneToTwo).GenerateNode();
        var source = new ScenarioMethod(ScenarioMethodType.OneToTwo).GenerateNode();
        var reads = 0;
        IEnumerable<ConnectionItem> Edges()
        {
            reads++;
            yield return new ConnectionItem { Source = split.Output[0], Target = leaf.Input[0] };
            yield return new ConnectionItem { Source = split.Output[1], Target = source.Input[0] };
        }

        Assert.IsFalse(ScenarioGraph.HasCycle(Edges()));
        Assert.AreEqual(1, reads);
        Assert.IsTrue(ScenarioGraph.WouldCreateCycle(Edges(), source.Output[0], split.Input[0]));
        Assert.AreEqual(2, reads);
        Assert.IsFalse(ScenarioGraph.WouldCreateCycle(Edges(), source.Output[0], leaf.Input[0]));
        Assert.AreEqual(3, reads);
        Assert.IsTrue(ScenarioGraph.HasCycle(Edges().Append(new ConnectionItem { Source = source.Output[0], Target = split.Input[0] })));
    }

    [TestMethod]
    public void CleanUnusedNode_RemovesOnlyLooseNodesAndVerifiesOnce()
    {
        var editor = new TaskEditorViewModel();
        using var graph = editor.Graph;
        try
        {
            var start = (ScenarioMethodNode)graph.Nodes[0];
            var tick = graph.Nodes[1];
            var branch = new ScenarioMethod(ScenarioMethodType.Condition).GenerateNode();
            graph.Nodes.Add(branch);
            editor.Connect(start.Output[0], branch.Input[0]);
            graph.Nodes.Add(new ScenarioMethod(ScenarioMethodType.OneToTwo).GenerateNode());
            graph.Nodes.Add(new KnotNodeViewModel());
            var errors = 0;
            branch.PropertyChanged += (_, change) =>
            {
                if (change.PropertyName == nameof(branch.RunError) && branch.RunError != null) errors++;
            };
            editor.IsModified = false;
            editor.IsPreview = true;
            editor.CleanUnusedNodeCommand.Execute(null);
            Assert.HasCount(5, graph.Nodes);
            Assert.IsFalse(editor.IsModified);
            editor.IsPreview = false;
            editor.CleanUnusedNodeCommand.Execute(null);
            Assert.IsTrue(editor.IsModified);
            CollectionAssert.AreEqual(new ScenarioNodeBase[] { start, tick, branch }, graph.Nodes.ToArray());
            Assert.AreSame(branch.Input[0], graph.Connections.Single().Target);
            Assert.AreEqual(1, errors);
            Assert.IsFalse(graph.HasInit);
            editor.IsModified = false;
            editor.CleanUnusedNodeCommand.Execute(null);
            Assert.AreEqual(1, errors);
            Assert.IsFalse(editor.IsModified);
        }
        finally { WeakReferenceMessenger.Default.UnregisterAll(editor); }
    }

    [TestMethod]
    public void Load_RegisteredGraph_UsesIsolatedDraftInputsFromFirstNotification()
    {
        var editor = new TaskEditorViewModel();
        using var saved = editor.Scenario;
        var files = new[] { "original" };
        saved.InputValue.Add("files", new CustomScenarioValue(typeof(string[]), files));
        CustomScenarioManger.CustomScenarios.Add(saved);
        try
        {
            var notified = false;
            editor.PropertyChanged += (_, change) =>
            {
                if (change.PropertyName != nameof(editor.InputValues)) return;
                notified = true;
                Assert.AreSame(editor.Graph.InputValue, editor.InputValues);
            };
            editor.Load(saved);
            Assert.IsTrue(notified);
            Assert.AreNotSame(saved.InputValue["files"], editor.InputValues["files"]);
            ((string[])editor.InputValues["files"].Value!)[0] = "edited";
            Assert.AreEqual("original", files[0]);
            editor.InputValues.Remove("files");
            Assert.IsEmpty(editor.Graph.InputValue);
            Assert.IsTrue(saved.InputValue.ContainsKey("files"));
        }
        finally
        {
            CustomScenarioManger.CustomScenarios.Remove(saved);
            WeakReferenceMessenger.Default.UnregisterAll(editor);
            if (editor.Graph != saved) editor.Graph.Dispose();
        }
    }

    [TestMethod]
    public void ConnectionEdits_CheckMissingInputOnceAndPreserveCycleErrors()
    {
        var editor = new TaskEditorViewModel();
        using var graph = editor.Graph;
        var start = (ScenarioMethodNode)graph.Nodes[0];
        var branch = new ScenarioMethod(ScenarioMethodType.Condition).GenerateNode();
        graph.Nodes.Add(branch);
        var errors = 0;
        branch.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(branch.RunError) && branch.RunError != null) errors++;
        };
        editor.Connect(start.Output[0], branch.Input[0]);
        Assert.AreEqual(1, errors);
        Assert.IsFalse(graph.HasInit);

        // A previously saved cycle can exist even though the editor rejects new ones.
        graph.Connections.Add(new ConnectionItem { Source = branch.Output[0], Target = branch.Input[0] });
        editor.DelConnectionCommand.Execute(graph.Connections[0]);
        Assert.IsFalse(graph.HasInit);
        Assert.IsTrue(graph.Nodes.All(node => node.Status == NodeStatus.Error));
        Assert.AreEqual(1, errors);
        Assert.AreEqual(default, graph.LastRun);
        WeakReferenceMessenger.Default.UnregisterAll(editor);
    }

    [TestMethod]
    public void ConnectionEdits_RevalidateAfterRewiringSplittingAndDeletingSource()
    {
        var editor = new TaskEditorViewModel();
        using var graph = editor.Graph;
        var start = (ScenarioMethodNode)graph.Nodes[0];
        var branch = new ScenarioMethod(ScenarioMethodType.Condition).GenerateNode();
        var constants = ScenarioMethodCategoryGroup.ForEditor(null, graph).Childrens["lang.kitopia.scenarios.base_types"];
        var flag = (ScenarioMethodNode)constants.Methods.Values.Single(n => n.Input[0].InputObject.SerializeType == typeof(bool)).Copy();
        var empty = (ScenarioMethodNode)flag.Copy();
        empty.Input[0].InputObject.Value = null;
        graph.Nodes.Add(branch);
        graph.Nodes.Add(flag);
        graph.Nodes.Add(empty);
        editor.Connect(start.Output[0], branch.Input[0]);
        Assert.AreEqual(NodeStatus.Error, branch.Status);
        editor.Connect(flag.Output[0], branch.Input[1]);
        Assert.IsTrue(graph.HasInit, graph.InitError);
        editor.Connect(empty.Output[0], branch.Input[1]);
        Assert.IsFalse(graph.HasInit);
        Assert.IsNotNull(branch.RunError);
        editor.Connect(flag.Output[0], branch.Input[1]);
        Assert.IsNull(branch.RunError);
        editor.SplitConnection(graph.Connections.Single(edge => edge.Target == branch.Input[1]), default);
        Assert.AreEqual(NodeStatus.PreliminaryVerified, branch.Status);
        editor.DelNodeCommand.Execute(flag);
        Assert.AreEqual(NodeStatus.Error, branch.Status);
        Assert.IsNotNull(branch.RunError);
        Assert.IsFalse(graph.HasInit);
        var knot = (KnotNodeViewModel)graph.Nodes[^1];
        Assert.IsNotNull(knot.Connector);
        editor.Connect(empty.Output[0], knot.Connector);
        Assert.AreEqual(NodeStatus.Error, branch.Status);
        Assert.AreEqual(default, graph.LastRun);
    }

    [TestMethod]
    public void Connect_FlowInput_AllowsBranchesToMerge()
    {
        var editor = new TaskEditorViewModel();
        var first = CreateConnector(typeof(NodeConnectorClass), ConnectorType.Output);
        var second = CreateConnector(typeof(NodeConnectorClass), ConnectorType.Output);
        var input = CreateConnector(typeof(NodeConnectorClass), ConnectorType.Input);
        editor.Connect(first, input);
        editor.Connect(second, input);

        Assert.HasCount(2, editor.Scenario.Connections);
        Assert.IsTrue(first.IsConnected);
        Assert.IsTrue(second.IsConnected);
    }

    [TestMethod]
    public void Connect_DataKnot_ReplacesIncomingSourceAndPreservesOutgoingConnection()
    {
        var editor = new TaskEditorViewModel();
        var first = CreateConnector(typeof(string), ConnectorType.Output);
        var second = CreateConnector(typeof(string), ConnectorType.Output);
        var knot = new KnotNodeViewModel();
        knot.Connector = new ConnectorItem
        {
            Source = knot, ConnectorType = ConnectorType.Both,
            InputObject = new CustomScenarioValue(typeof(string), null!)
        };
        var input = CreateConnector(typeof(string), ConnectorType.Input);
        editor.Connect(first, knot.Connector);
        editor.Connect(knot.Connector, input);

        editor.Connect(second, knot.Connector);

        Assert.HasCount(2, editor.Scenario.Connections);
        Assert.IsFalse(first.IsConnected);
        Assert.IsTrue(knot.Connector.IsConnected);
        Assert.AreSame(second, editor.Scenario.Connections.Single(edge => edge.Target == knot.Connector).Source);
        Assert.AreSame(knot.Connector, editor.Scenario.Connections.Single(edge => edge.Target == input).Source);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void NodeSearch_MultiplePorts_RanksAndConnectsTheChosenPort(bool reverse)
    {
        var previous = ScenarioMethodCategoryGroup.RootScenarioMethodCategoryGroup;
        var root = new ScenarioMethodCategoryGroup { Name = "Fixtures" };
        var source = CreateConnector(typeof(int), reverse ? ConnectorType.Input : ConnectorType.Output);
        var direction = reverse ? ConnectorType.Output : ConnectorType.Input;
        ScenarioMethodNode Add(string title, Type type)
        {
            var node = (ScenarioMethodNode)CreateConnector(type, direction).Source;
            node.Title = title;
            root.Methods.Add(title, node);
            return node;
        }
        Add("A generic", typeof(object));
        if (!reverse) Add("B numeric", typeof(double));
        var exact = Add("Z exact", typeof(object));
        var ports = reverse ? exact.Output : exact.Input;
        for (var i = 1; i <= 2; i++)
            ports.Add(new ConnectorItem
            {
                Source = exact, ConnectorType = direction, Title = $"Port {i}", IsAdvanced = i == 2,
                InputObject = new CustomScenarioValue(typeof(int), null!)
            });
        ScenarioMethodCategoryGroup.RootScenarioMethodCategoryGroup = root;
        try
        {
            var editor = new TaskEditorViewModel();
            var search = new TaskNodeSearchViewModel(source, editor, default);
            Assert.AreSame(exact, search.FilteredNodes[0].Node);
            Assert.AreEqual("A generic", search.FilteredNodes.Last().Title);
            Assert.AreSame(ports[1], search.SelectedNode!.Port);
            search.SearchText = "Fixtures";
            Assert.AreSame(exact, search.SelectedNode!.Node);
            search.SelectedNode.NextPort();
            Assert.AreSame(ports[2], search.SelectedNode.Port);
            search.ActivateSelection();
            var added = (ScenarioMethodNode)editor.Graph.Nodes.Last();
            Assert.IsTrue(added.ShowAdvanced);
            var edge = editor.Graph.Connections.Single();
            Assert.AreSame(reverse ? added.Output[2] : source, edge.Source);
            Assert.AreSame(reverse ? source : added.Input[2], edge.Target);
        }
        finally
        {
            ScenarioMethodCategoryGroup.RootScenarioMethodCategoryGroup = previous;
        }
    }

    [TestMethod]
    public void NodeSearch_IdenticalFlowOutputs_ShowsAndConnectsSecondOutputInCanvasOrder()
    {
        var editor = new TaskEditorViewModel();
        var input = CreateConnector(typeof(NodeConnectorClass), ConnectorType.Input);
        var picker = new TaskNodeSearchViewModel(input, editor, default);
        var split = picker.FilteredNodes.Single(n => n.Node.ScenarioMethod is { Type: ScenarioMethodType.OneToTwo });
        Assert.AreEqual(split.Ports[0].Title, split.Ports[1].Title);
        StringAssert.StartsWith(split.PortLabel, "#1 ");
        split.NextPort();
        StringAssert.StartsWith(split.PortLabel, "#2 ");
        picker.ConfirmSelect(split);
        var added = (ScenarioMethodNode)editor.Graph.Nodes.Last();
        var edge = editor.Graph.Connections.Single();
        Assert.AreSame(added.Output[1], edge.Source);
        Assert.AreSame(input, edge.Target);
    }

    [TestMethod]
    public void NodeSearch_Flow_GroupsAreCollapsedAndRecentPickIsRecommendedOnce()
    {
        var previous = ScenarioMethodCategoryGroup.RootScenarioMethodCategoryGroup;
        var root = new ScenarioMethodCategoryGroup { Name = "Fixtures" };
        foreach (var title in new[] { "Read file", "Read", "Read more", "Open" })
        {
            var node = (ScenarioMethodNode)CreateConnector(typeof(NodeConnectorClass), ConnectorType.Input).Source;
            node.Title = title;
            root.Methods.Add(title, node);
        }
        ScenarioMethodCategoryGroup.RootScenarioMethodCategoryGroup = root;
        try
        {
            var editor = new TaskEditorViewModel();
            var source = CreateConnector(typeof(NodeConnectorClass), ConnectorType.Output);
            var picker = new TaskNodeSearchViewModel(source, editor, default);
            var group = picker.Rows.OfType<NodeSearchGroup>().Single(g => g.Name == "Fixtures");
            Assert.IsFalse(group.Expanded);
            picker.SelectedRow = group;
            picker.ActivateSelection();
            Assert.IsTrue(group.Expanded);
            picker.SearchText = "Read";
            Assert.AreEqual("Read", picker.SelectedNode!.Title);
            picker.ConfirmSelect(picker.FilteredNodes.Single(item => item.Title == "Read more"));
            var next = new TaskNodeSearchViewModel(source, editor, default);
            Assert.AreEqual("Read more", next.SelectedNode!.Title);
            Assert.AreEqual(1, next.Rows.OfType<NodeSearchGroup>().SelectMany(g => g.Items).Count(i => i.Title == "Read more"));
            next.SearchText = "Read";
            Assert.AreEqual("Read", next.SelectedNode!.Title);
        }
        finally
        {
            ScenarioMethodCategoryGroup.RootScenarioMethodCategoryGroup = previous;
        }
    }

    private static ConnectorItem CreateConnector(Type type, ConnectorType direction, Type? showType = null)
    {
        var node = new ScenarioMethodNode
        {
            Title = "connection fixture", ScenarioMethod = new ScenarioMethod(ScenarioMethodType.Default)
        };
        var connector = new ConnectorItem
        {
            Source = node,
            ConnectorType = direction,
            InputObject = new CustomScenarioValue { SerializeType = type, ShowType = showType ?? type }
        };
        if (direction == ConnectorType.Input) node.Input.Add(connector);
        else node.Output.Add(connector);
        return connector;
    }

    private sealed class CustomEditor;
    private class BaseValue;
    private sealed class DerivedValue : BaseValue;
}
