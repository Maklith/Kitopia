using System.Collections.Frozen;
using PluginCore.SearchWindow.InputData;
using PluginCore.SearchWindow.InputDataAnalyzer;

namespace Kitopia.Desktop.Features.Search.InputProcessing;

public class KnowCommandIdentifier : IInputDataIdentifier
{
    private static readonly FrozenSet<string> KnownCommands = FrozenSet.ToFrozenSet(
    [
        "cmd", "powershell", "wsl", "bash", "ping", "ipconfig", "nslookup", "tracert", "netstat", "arp", "route",
        "telnet", "ftp", "ssh", "scp", "sftp", "rsync", "nmap", "nc", "curl", "wget", "git", "svn", "hg", "docker",
        "docker-compose", "kubectl", "helm", "minikube"
    ], StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> KnownCommandsLookup =
        KnownCommands.GetAlternateLookup<ReadOnlySpan<char>>();

    public IEnumerable<InputData> IdentifyInputData(InputDataAnalyzeTimeFlags analyzeTimeFlags, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            yield break;

        var trimmed = value.AsSpan().Trim();
        var tokenEnd = 0;
        while (tokenEnd < trimmed.Length && !char.IsWhiteSpace(trimmed[tokenEnd]))
            tokenEnd++;

        if (!KnownCommandsLookup.Contains(trimmed[..tokenEnd]))
            yield break;

        yield return new InputData
        {
            InputType = InputType.命令,
            Data = trimmed.ToString()
        };
    }
}
