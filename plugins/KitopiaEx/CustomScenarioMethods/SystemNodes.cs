using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PluginCore.CustomScenario.Attribute.Scenario;
using PluginCore.Localization;

namespace KitopiaEx.CustomScenarioMethods;

[ScenarioMethodCategory("lang.kitopiaex.system.category")]
public sealed class SystemNodes
{
    [ScenarioMethod("lang.kitopiaex.system.environment", "name=lang.kitopiaex.system.variable",
        "fallback=lang.kitopiaex.utility.fallback", "return=lang.kitopiaex.text", Id = "system.environment")]
    public string ReadEnvironment([SelfInput] string name = "PATH", [SelfInput] string fallback = "", CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return Environment.GetEnvironmentVariable(name) ?? fallback;
    }

    [AutoUnbox]
    public sealed record CommandResult([property: AutoUnboxProperty] string Stdout,
        [property: AutoUnboxProperty] string Stderr, [property: AutoUnboxProperty] int ExitCode);

    [ScenarioMethod("lang.kitopiaex.system.command", "command=lang.kitopiaex.system.script",
        "shell=lang.kitopiaex.system.shell", "directory=lang.kitopiaex.utility.directory", "timeout=lang.kitopiaex.utility.timeout",
        "Stdout=lang.kitopiaex.system.stdout", "Stderr=lang.kitopiaex.system.stderr", "ExitCode=lang.kitopiaex.system.exit_code",
        Id = "system.command")]
    public async Task<CommandResult> Command([SelfInput] string command = "", [SelfInput] string shell = "auto",
        [SelfInput] string directory = "", [SelfInput] int timeout = 30000, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(timeout);
        var interpreter = shell.Trim().ToLowerInvariant();
        if (interpreter == "auto") interpreter = OperatingSystem.IsWindows() ? "cmd" : "sh";
        var start = new ProcessStartInfo
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = directory.Length == 0 ? "" : Path.GetFullPath(directory)
        };
        switch (interpreter)
        {
            case "cmd" when OperatingSystem.IsWindows():
                start.FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe");
                // cmd /s removes the outer quote pair; ArgumentList uses different escaping rules.
                start.Arguments = $"/d /s /c \"{command}\"";
                break;
            case "powershell" when OperatingSystem.IsWindows():
            case "pwsh":
                start.FileName = interpreter == "pwsh" ? "pwsh" :
                    Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
                start.ArgumentList.Add("-NoProfile");
                start.ArgumentList.Add("-NonInteractive");
                start.ArgumentList.Add("-Command");
                start.ArgumentList.Add(command);
                break;
            case "sh":
                start.FileName = OperatingSystem.IsWindows() ? "sh" : "/bin/sh";
                start.ArgumentList.Add("-c");
                start.ArgumentList.Add(command);
                break;
            default: throw new ArgumentException(nameof(shell));
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        using var process = Process.Start(start) ?? throw new InvalidOperationException();
        try
        {
            process.StandardInput.Close();
            var stdout = ReadOutput(process.StandardOutput, limit.Token);
            var stderr = ReadOutput(process.StandardError, limit.Token);
            await Task.WhenAll(stdout, stderr, process.WaitForExitAsync(limit.Token)).WaitAsync(limit.Token).ConfigureAwait(false);
            return new CommandResult(await stdout, await stderr, process.ExitCode);
        }
        catch
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) when (process.HasExited) { }
            ct.ThrowIfCancellationRequested();
            if (limit.IsCancellationRequested) throw new TimeoutException(Lang.Get("lang.kitopiaex.system.timed_out"));
            throw;
        }
    }

    private static async Task<string> ReadOutput(StreamReader reader, CancellationToken ct)
    {
        const int maxChars = 1024 * 1024;
        var output = new StringBuilder();
        var buffer = new char[4096];
        while (await reader.ReadAsync(buffer, ct).ConfigureAwait(false) is var count && count > 0)
        {
            // Keep draining both pipes even after the limit, otherwise the child can block on write.
            if (output.Length <= maxChars) output.Append(buffer, 0, count);
        }
        if (output.Length > maxChars) throw new InvalidDataException(Lang.Get("lang.kitopiaex.system.output_limit"));
        return output.ToString();
    }
}
