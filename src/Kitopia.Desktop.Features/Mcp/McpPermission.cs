using System.ComponentModel;

namespace Kitopia.Desktop.Features.Mcp;

public enum McpPermission
{
    [Description("lang.kitopia.mcp.ask")] Ask,
    [Description("lang.kitopia.mcp.allow")] Allow,
    [Description("lang.kitopia.mcp.deny")] Deny
}
