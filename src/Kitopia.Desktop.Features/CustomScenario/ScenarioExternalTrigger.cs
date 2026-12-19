using System.Diagnostics.CodeAnalysis;

namespace Kitopia.Desktop.Features.CustomScenario;

internal enum ScenarioExternalTriggerKind
{
    File,
    Directory,
    Process
}

internal sealed record ScenarioExternalTrigger(
    ScenarioExternalTriggerKind Kind,
    string Value,
    string Trigger)
{
    private const string FilePrefix = "file:";
    private const string DirectoryPrefix = "directory:";
    private const string ProcessPrefix = "process:";

    internal static bool IsReserved(string? trigger) => trigger != null &&
        (trigger.StartsWith(FilePrefix, StringComparison.Ordinal) ||
         trigger.StartsWith(DirectoryPrefix, StringComparison.Ordinal) ||
         trigger.StartsWith(ProcessPrefix, StringComparison.Ordinal));

    internal static bool TryParse(string? trigger, [NotNullWhen(true)] out ScenarioExternalTrigger? result)
    {
        result = null;
        if (trigger is null || trigger.Length > 2048 || trigger.Any(char.IsControl)) return false;

        ScenarioExternalTriggerKind kind;
        string prefix;
        if (trigger.StartsWith(FilePrefix, StringComparison.Ordinal))
            (kind, prefix) = (ScenarioExternalTriggerKind.File, FilePrefix);
        else if (trigger.StartsWith(DirectoryPrefix, StringComparison.Ordinal))
            (kind, prefix) = (ScenarioExternalTriggerKind.Directory, DirectoryPrefix);
        else if (trigger.StartsWith(ProcessPrefix, StringComparison.Ordinal))
            (kind, prefix) = (ScenarioExternalTriggerKind.Process, ProcessPrefix);
        else
            return false;

        var value = trigger[prefix.Length..].Trim();
        if (value.Length == 0) return false;

        if (kind is ScenarioExternalTriggerKind.File or ScenarioExternalTriggerKind.Directory)
        {
            if (!Path.IsPathFullyQualified(value)) return false;
            try { value = Path.GetFullPath(value); }
            catch (ArgumentException) { return false; }
            catch (NotSupportedException) { return false; }
            catch (IOException) { return false; }

            if (kind == ScenarioExternalTriggerKind.File)
            {
                var fileName = Path.GetFileName(value);
                if (string.IsNullOrEmpty(fileName) || fileName is "." or ".." ||
                    fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
            }
            else
            {
                value = Path.TrimEndingDirectorySeparator(value);
            }
        }
        else
        {
            if (value.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) value = value[..^4].TrimEnd();
            if (value.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || value is "." or "..") return false;
            if (value.Length == 0 || value.Contains(Path.DirectorySeparatorChar) ||
                value.Contains(Path.AltDirectorySeparatorChar) || value.Contains('\\') ||
                value.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
        }

        var canonical = prefix + value;
        if (canonical.Length > 2048) return false;
        result = new ScenarioExternalTrigger(kind, value, canonical);
        return true;
    }

    internal static bool IsWatchable(ScenarioExternalTrigger trigger)
    {
        if (trigger.Kind == ScenarioExternalTriggerKind.Process) return true;
        if (trigger.Kind == ScenarioExternalTriggerKind.File && Directory.Exists(trigger.Value)) return false;
        var directory = trigger.Kind == ScenarioExternalTriggerKind.Directory
            ? trigger.Value
            : Path.GetDirectoryName(trigger.Value);
        return !string.IsNullOrEmpty(directory) && Directory.Exists(directory);
    }

    internal static string Canonicalize(string trigger) =>
        TryParse(trigger, out var parsed) ? parsed.Trigger : trigger;

    internal static string Prefix(ScenarioExternalTriggerKind kind) => kind switch
    {
        ScenarioExternalTriggerKind.File => FilePrefix,
        ScenarioExternalTriggerKind.Directory => DirectoryPrefix,
        ScenarioExternalTriggerKind.Process => ProcessPrefix,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null)
    };

    internal static bool? IsProcessRunning(string name, bool captureStart, out ScenarioRunInputs? start)
    {
        start = null;
        try
        {
            var processes = System.Diagnostics.Process.GetProcessesByName(name);
            try
            {
                if (processes.Length == 0) return false;
                if (!captureStart) return true;

                // Sample metadata only on a rising edge, from the same process that matched.
                var process = processes[0];
                var now = DateTimeOffset.Now;
                var processName = name;
                string? executable = null;
                try
                {
                    processName = process.ProcessName;
                    executable = process.MainModule?.FileName;
                }
                catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or
                    UnauthorizedAccessException or NotSupportedException or IOException)
                {
                    // An exited or protected process still counts as a detected start.
                }
                start = new ScenarioRunInputs
                {
                    TriggerKind = "process", TriggerTime = now, ProcessName = processName,
                    Pid = process.Id, Executable = executable
                };
                return true;
            }
            finally
            {
                foreach (var process in processes) process.Dispose();
            }
        }
        catch (ArgumentException) { return null; }
        catch (InvalidOperationException) { return null; }
        catch (System.ComponentModel.Win32Exception) { return null; }
    }
}
