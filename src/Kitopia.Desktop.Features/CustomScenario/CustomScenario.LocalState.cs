using System.Text.Json;
using Kitopia.Desktop.Features.Utils;
using PluginCore;

namespace Kitopia.Desktop.Features.CustomScenario;

public partial class CustomScenario
{
    private sealed record LocalState(DateTime LastRun, HotKeyModel? RunHotKey, HotKeyModel? StopHotKey);

    // Scenario storage nodes use hex-encoded keys with a .txt extension, never this file.
    private string? LocalStatePath => Guid.TryParse(Uuid, out var id)
        ? Path.Combine(KitopiaPaths.GetScenarioDataDirectory(id), "local.json") : null;

    internal void RestoreLocalState()
    {
        if (LocalStatePath is not { } path || !File.Exists(path)) return;
        try
        {
            var state = JsonSerializer.Deserialize<LocalState>(File.ReadAllBytes(path)) ?? throw new JsonException();
            (LastRun, RunHotKey, StopHotKey) = (state.LastRun, state.RunHotKey, state.StopHotKey);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            // A stale shortcut in a legacy graph is not a fallback for a damaged local binding.
            RunHotKey = StopHotKey = null;
            Logger.Warning(error, "无法读取情景本机状态: {Scenario}", Name);
        }
    }

    internal void PersistLocalState()
    {
        if (LocalStatePath is not { } path || LastRun == default && RunHotKey is null && StopHotKey is null) return;
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, Path.GetRandomFileName());
        try
        {
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(new LocalState(LastRun, RunHotKey, StopHotKey)));
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    internal void DeleteLocalState()
    {
        lock (_runGate)
        {
            _savedTriggers = null;
            if (LocalStatePath is not { } path || !File.Exists(path)) return;
            try { File.Delete(path); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Logger.Warning(error, "无法删除情景本机状态: {Scenario}", Name);
            }
        }
    }
}
