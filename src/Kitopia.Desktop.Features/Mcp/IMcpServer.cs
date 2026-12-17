namespace Kitopia.Desktop.Features.Mcp;

public interface IMcpServer
{
    bool IsRunning { get; }
    string? Error { get; }
    Task RestartAsync();
}
