using System.Runtime.CompilerServices;
using PluginCore.CustomScenario.Attribute.Scenario;

namespace KitopiaTest.PluginSdk;

#if INHERITED_ID
public class BaseNodes
{
    [ScenarioMethod(Id = "inherited")]
    public virtual void Invoke(CancellationToken token) { }
}

public sealed class DerivedNodes : BaseNodes
{
    public override void Invoke(CancellationToken token) { }
}
#endif

public sealed class ScenarioNodes
{
    [ModuleInitializer]
    internal static void Initialize() => throw new InvalidOperationException("The build must never execute plugin code.");

    [ScenarioMethod("first", "value=Value", Id = "z.first", Aliases = ["legacy.z", "legacy.a"])]
    [ScenarioMethod("second", Id = "a.second")]
    public void Run(string value, CancellationToken token) { }

#if MISSING_ID
    [ScenarioMethod("missing")]
#elif BLANK_ID
    [ScenarioMethod("blank", Id = "  ")]
#elif DUPLICATE_ID
    [ScenarioMethod("duplicate", Id = "z.first")]
#elif ALIAS_ID
    [ScenarioMethod("collision", Id = "overload", Aliases = ["a.second"])]
#elif ALIAS_ALIAS
    [ScenarioMethod("collision", Id = "overload", Aliases = ["legacy.a"])]
#elif BLANK_ALIAS
    [ScenarioMethod("blank", Id = "overload", Aliases = [" "])]
#elif PADDED_ID
    [ScenarioMethod("padded", Id = " overload")]
#elif CONTROL_ALIAS
    [ScenarioMethod("control", Id = "overload", Aliases = ["old\tid"])]
#elif LONG_ID
    [ScenarioMethod("long", Id = LongPart + LongPart + LongPart + LongPart + "x")]
#else
    [ScenarioMethod(Id = "overload")]
#endif
    public void Run(int value, CancellationToken? token) { }

#if LONG_ID
    private const string LongPart = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
#endif

#if PRIVATE_METHOD
    [ScenarioMethod("not public", Id = "private")]
    private void Hidden(CancellationToken token) { }
#elif NO_TOKEN
    [ScenarioMethod("no token", Id = "no.token")]
    public void Hidden() { }
#endif
}
