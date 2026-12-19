using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PluginCore;
using PluginCore.CustomScenario.Attribute.Scenario;
using PluginCore.Localization;

namespace KitopiaEx.CustomScenarioMethods;

[ScenarioMethodCategory("lang.kitopiaex.process.category")]
public sealed class ProcessNodes
{
    private const string Cancellation = "ct=lang.kitopiaex.utility.cancellation";

    internal static string NormalizeName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        name = HotKeyModel.NormalizeProcessName(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return name;
    }

    [ScenarioMethod("lang.kitopiaex.process.running", "name=lang.kitopiaex.process.name", Cancellation,
        "return=lang.kitopiaex.utility.result", Id = "process.running")]
    public static bool IsRunning([SelfInput, Required] string name = "", CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var matches = Process.GetProcessesByName(NormalizeName(name));
        foreach (var process in matches) process.Dispose();
        ct.ThrowIfCancellationRequested();
        return matches.Length != 0;
    }

    [AutoUnbox]
    public sealed record ProcessList([property: AutoUnboxProperty] IReadOnlyList<int> Ids,
        [property: AutoUnboxProperty] IReadOnlyList<string> Names);

    [ScenarioMethod("lang.kitopiaex.process.list", Cancellation, "Ids=lang.kitopiaex.process.ids",
        "Names=lang.kitopiaex.process.names", Id = "process.list")]
    public static ProcessList GetProcesses(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var processes = Process.GetProcesses();
        try
        {
            List<int> ids = [];
            List<string> names = [];
            foreach (var process in processes)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var name = process.ProcessName;
                    ids.Add(process.Id);
                    names.Add(name);
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
                {
                    // A process can exit or become inaccessible after the snapshot.
                }
            }
            return new ProcessList(ids, names);
        }
        finally
        {
            foreach (var process in processes) process.Dispose();
        }
    }

    [ScenarioMethod("lang.kitopiaex.process.wait_exit", "pid=lang.kitopiaex.process.pid",
        "timeout=lang.kitopiaex.utility.timeout", Cancellation, "return=lang.kitopiaex.utility.result", Id = "process.wait-exit")]
    public static async Task<bool> WaitForExit([SelfInput] int pid = 0, [SelfInput] int timeout = 5000,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pid);
        ArgumentOutOfRangeException.ThrowIfNegative(timeout);
        Process process;
        try { process = Process.GetProcessById(pid); }
        catch (ArgumentException) { return true; }
        using (process)
        {
            if (timeout == 0) return process.HasExited;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(timeout);
            try
            {
                await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException) when (limit.IsCancellationRequested)
            {
                ct.ThrowIfCancellationRequested();
                return false;
            }
        }
    }

    [ScenarioMethod("lang.kitopiaex.process.start", "executable=lang.kitopiaex.process.executable",
        "arguments=lang.kitopiaex.process.arguments", "directory=lang.kitopiaex.utility.directory", Cancellation,
        "return=lang.kitopiaex.process.pid", Id = "process.start")]
    public static int StartApplication([SelfInput, Required] string executable = "", [SelfInput] string arguments = "[]",
        [SelfInput] string directory = "", CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        if (!Path.IsPathFullyQualified(executable) || executable.Contains('\0') ||
            OperatingSystem.IsWindows() && !Path.GetExtension(executable).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException(Lang.Get("lang.kitopiaex.process.invalid_path"), nameof(executable));
        var start = new ProcessStartInfo(Path.GetFullPath(executable))
        {
            UseShellExecute = false,
            WorkingDirectory = directory.Length == 0 ? "" : Path.GetFullPath(directory)
        };
        var values = JsonSerializer.Deserialize<string[]>(arguments) ??
            throw new ArgumentException(Lang.Get("lang.kitopiaex.process.invalid_arguments"), nameof(arguments));
        foreach (var value in values)
        {
            ct.ThrowIfCancellationRequested();
            if (value is null || value.Contains('\0'))
                throw new ArgumentException(Lang.Get("lang.kitopiaex.process.invalid_arguments"), nameof(arguments));
            start.ArgumentList.Add(value);
        }
        ct.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new InvalidOperationException(Lang.Get("lang.kitopiaex.process.start_failed"));
        return process.Id;
    }
}
