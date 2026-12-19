using System.Collections;
using System.Numerics;
using PluginCore.CustomScenario;

namespace Kitopia.Desktop.Features.CustomScenario;

public partial class ScenarioMethod
{
    internal bool HasBody => Type is ScenarioMethodType.ForEach or ScenarioMethodType.Repeat or
        ScenarioMethodType.While or ScenarioMethodType.Try or ScenarioMethodType.WaitUntil;

    internal int BodyPorts => Type switch
    {
        ScenarioMethodType.ForEach => 3,
        ScenarioMethodType.Repeat or ScenarioMethodType.While or ScenarioMethodType.Try => 2,
        _ => 0
    };

    internal bool HasPortCount => Type is ScenarioMethodType.OneToMany or ScenarioMethodType.Switch
        or ScenarioMethodType.CreateList or ScenarioMethodType.Concat;

    private void ConfigureControl(ScenarioMethodNode node)
    {
        const string prefix = "lang.kitopia.flow.";
        node.Title = prefix + Type.ToString().ToLowerInvariant();
        void Input(string id, Type type, object? value = null, bool literal = false) => node.Input.Add(new ConnectorItem
        {
            Source = node, Title = id == "flow" ? "lang.kitopia.stream_input" : prefix + id,
            BindingName = id, OnlySelfInput = literal,
            InputObject = new CustomScenarioValue(type, value!) { IsSelf = value != null }
        });
        void Output(string id, Type? type = null) => node.Output.Add(new ConnectorItem
        {
            Source = node, ConnectorType = ConnectorType.Output,
            BindingName = id == "done" && !HasBody ? "flow" : id,
            Title = id == "done" ? "lang.kitopia.stream_output" : prefix + id,
            InputObject = new CustomScenarioValue(type ?? typeof(NodeConnectorClass), null!)
        });

        Input("flow", typeof(NodeConnectorClass));
        switch (Type)
        {
            case ScenarioMethodType.TriggerContext:
                Output("done");
                Output("triggerKind", typeof(string));
                Output("path", typeof(string));
                Output("directory", typeof(string));
                Output("change", typeof(string));
                Output("time", typeof(string));
                Output("processName", typeof(string));
                Output("pid", typeof(int));
                Output("executable", typeof(string));
                Output("scheduledTime", typeof(string));
                Output("window", typeof(nint));
                Output("x", typeof(int));
                Output("y", typeof(int));
                break;
            case ScenarioMethodType.Repeat:
            case ScenarioMethodType.While:
                if (Type == ScenarioMethodType.While) Input("condition", typeof(bool));
                Input(Type == ScenarioMethodType.Repeat ? "count" : "limit", typeof(int),
                    Type == ScenarioMethodType.Repeat ? 1 : 100);
                Output("body");
                Output("index", typeof(int));
                Output("done");
                Output("iterations", typeof(int));
                break;
            case ScenarioMethodType.Try:
                Input("retries", typeof(int), 0);
                Input("interval", typeof(int), 500);
                Output("body");
                Output("attempt", typeof(int));
                Output("success");
                Output("failure");
                Output("error", typeof(string));
                Output("failedNode", typeof(string));
                Output("attempts", typeof(int));
                Output("finally");
                break;
            case ScenarioMethodType.WaitUntil:
                Input("condition", typeof(bool));
                Input("timeout", typeof(int), 10000);
                Input("interval", typeof(int), 250);
                Output("matched");
                Output("timedOut");
                Output("satisfied", typeof(bool));
                break;
            case ScenarioMethodType.Throw:
                Input("message", typeof(string), "");
                break;
            case ScenarioMethodType.Return:
                Input("result", typeof(string), "");
                break;
            case ScenarioMethodType.Select:
                Input("condition", typeof(bool), false);
                Input("whenTrue", typeof(object));
                Input("whenFalse", typeof(object));
                Output("done");
                Output("value", typeof(object));
                break;
            case ScenarioMethodType.Switch:
            case ScenarioMethodType.CreateList:
            case ScenarioMethodType.Concat:
                Input("portCount", typeof(int), 2, true);
                if (Type == ScenarioMethodType.Switch) Output("otherwise");
                else
                {
                    Output("done");
                    if (Type == ScenarioMethodType.Concat) Output("result", typeof(string));
                    else Output("items", typeof(IReadOnlyList<string>));
                }
                AddInputs(node, 2);
                break;
            case ScenarioMethodType.ListAt:
            case ScenarioMethodType.ListCount:
                Input("items", typeof(IEnumerable));
                Output("done");
                if (Type == ScenarioMethodType.ListAt)
                {
                    Input("index", typeof(int), 0);
                    Output("value", typeof(object));
                }
                else Output("count", typeof(int));
                break;
            case ScenarioMethodType.StoreValue:
            case ScenarioMethodType.ReadValue:
            case ScenarioMethodType.DeleteValue:
                Input("key", typeof(string), "");
                Output("done");
                if (Type == ScenarioMethodType.StoreValue) Input("value", typeof(string), "");
                else if (Type == ScenarioMethodType.ReadValue)
                {
                    Output("found", typeof(bool));
                    Output("value", typeof(string));
                }
                break;
            case ScenarioMethodType.Increment:
            case ScenarioMethodType.Decrement:
            case ScenarioMethodType.IsZero:
                Input("value", typeof(BigInteger), BigInteger.Zero);
                Output("done");
                Output(Type == ScenarioMethodType.IsZero ? "isZero" : "value",
                    Type == ScenarioMethodType.IsZero ? typeof(bool) : typeof(BigInteger));
                break;
            case ScenarioMethodType.Break:
            case ScenarioMethodType.Continue:
            case ScenarioMethodType.Stop:
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(Type));
        }
    }

    internal static void AddInputs(ScenarioMethodNode node, int count)
    {
        var branch = node.ScenarioMethod.Type == ScenarioMethodType.Switch;
        while (node.Input.Count < count + 2)
        {
            var index = node.Input.Count - 1;
            node.Input.Add(new ConnectorItem
            {
                Source = node, BindingName = (branch ? "case" : "item") + index,
                Title = branch ? "lang.kitopia.flow.condition" : "lang.kitopia.nodes.text",
                InputObject = new CustomScenarioValue(branch ? typeof(bool) : typeof(string), branch ? false : "") { IsSelf = true }
            });
            if (branch) node.Output.Add(new ConnectorItem
            {
                Source = node, BindingName = "case" + index, Title = "lang.kitopia.flow.matched",
                ConnectorType = ConnectorType.Output, InputObject = new CustomScenarioValue(typeof(NodeConnectorClass), null!)
            });
        }
    }
}
