namespace Kitopia.Desktop.Features.CustomScenario;

public partial class CustomScenario
{
    // StartRun captures the caller's execution context. Other callers of the same saved graph
    // must not see the editor session, even while collecting inputs or finishing a previous run.
    private readonly AsyncLocal<ScenarioDebugger?> _debugger = new();

    internal ScenarioDebugger? Debugger
    {
        get => _debugger.Value;
        set => _debugger.Value = value;
    }
}
