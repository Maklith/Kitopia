namespace Kitopia.Desktop.Features.CustomScenario;

public class CustomScenarioChangeMsg
{
    public ConnectorItem? ConnectorItem;
    public required CustomScenario CustomScenario;

    public required string Name;
    public ScenarioMethodNode? ScenarioMethodNode;

    /// <summary>
    /// 0来自连接器的修改
    /// 1来自情景属性的修改
    /// </summary>
    public int Type = 0;
}