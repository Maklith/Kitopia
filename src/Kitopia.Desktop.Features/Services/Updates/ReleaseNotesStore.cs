using System.Text.Json;
using Kitopia.Desktop.Features.Utils;
using NuGet.Versioning;
using Serilog;

namespace Kitopia.Desktop.Features.Services.Updates;

public sealed record StoredReleaseNotes(
    string Version,
    string Markdown,
    string? OriginalMarkdown = null,
    DateTimeOffset? PublishedAt = null,
    bool WasSilentUpdate = false);

public sealed record ReleaseNotesState(
    string? LastSeenVersion = null,
    StoredReleaseNotes? Current = null,
    StoredReleaseNotes? Pending = null);

public sealed class ReleaseNotesStore
{
    private static readonly ILogger Logger = LogManager.Logger.ForContext<ReleaseNotesStore>();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly string _filePath;
    private readonly Lock _gate = new();

    public ReleaseNotesStore(string? filePath = null)
    {
        _filePath = string.IsNullOrWhiteSpace(filePath)
            ? Path.Combine(KitopiaPaths.AppRoot, "release_notes.json")
            : filePath;
    }

    public void SavePending(string version, string? markdown, string? originalMarkdown = null,
        DateTimeOffset? publishedAt = null, bool wasSilentUpdate = false)
    {
        if (!TryNormalizeVersion(version, out _, out var normalized))
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(markdown))
        {
            return;
        }

        var original = string.IsNullOrWhiteSpace(originalMarkdown) ? null : originalMarkdown;
        if (string.Equals(original, markdown, StringComparison.Ordinal))
        {
            original = null;
        }

        lock (_gate)
        {
            var state = LoadLocked();
            var pending = new StoredReleaseNotes(normalized, markdown, original, publishedAt, wasSilentUpdate);
            SaveLocked(state with { Pending = pending });
        }
    }

    public StoredReleaseNotes? PromotePendingForCurrentVersion(string currentVersion)
    {
        if (!TryNormalizeVersion(currentVersion, out var current, out var normalizedCurrent))
        {
            return null;
        }

        lock (_gate)
        {
            var state = LoadLocked();
            var hasLastSeen = TryNormalizeVersion(state.LastSeenVersion, out var lastSeen, out _);
            NuGetVersion pendingVersion = null!;
            var hasPending = state.Pending is not null &&
                             TryNormalizeVersion(state.Pending.Version, out pendingVersion, out _);
            NuGetVersion storedCurrent = null!;
            var hasCurrent = state.Current is not null &&
                             TryNormalizeVersion(state.Current.Version, out storedCurrent, out _);

            var pendingMatchesCurrent = hasPending &&
                                        VersionComparer.VersionRelease.Compare(pendingVersion, current) == 0;
            var currentMatchesCurrent = hasCurrent &&
                                        VersionComparer.VersionRelease.Compare(storedCurrent, current) == 0;

            var isFreshInstall = !hasLastSeen && !pendingMatchesCurrent && !currentMatchesCurrent;
            if (isFreshInstall)
            {
                var updated = state with
                {
                    LastSeenVersion = normalizedCurrent,
                    Current = null,
                    Pending = ClearIfNotNewer(state.Pending, current)
                };
                SaveLocked(updated);
                return null;
            }

            if (hasLastSeen && VersionComparer.VersionRelease.Compare(current, lastSeen!) < 0)
            {
                return null;
            }

            var isUpgrade = !hasLastSeen || VersionComparer.VersionRelease.Compare(current, lastSeen!) > 0;
            if (!isUpgrade)
            {
                var cleanedPending = ClearIfNotNewer(state.Pending, current);
                if (!ReferenceEquals(cleanedPending, state.Pending))
                {
                    SaveLocked(state with { Pending = cleanedPending });
                }

                return null;
            }

            if (pendingMatchesCurrent && !string.IsNullOrWhiteSpace(state.Pending!.Markdown))
            {
                var promoted = state.Pending with { Version = normalizedCurrent };
                SaveLocked(state with { Current = promoted, Pending = null });
                return promoted;
            }

            if (currentMatchesCurrent && !string.IsNullOrWhiteSpace(state.Current!.Markdown))
            {
                return state.Current;
            }

            SaveLocked(state with
            {
                LastSeenVersion = normalizedCurrent,
                Current = null,
                Pending = ClearIfNotNewer(state.Pending, current)
            });
            return null;
        }
    }

    public void MarkVersionSeen(string currentVersion)
    {
        if (!TryNormalizeVersion(currentVersion, out _, out var normalizedCurrent))
        {
            return;
        }

        lock (_gate)
        {
            var state = LoadLocked();
            if (string.Equals(state.LastSeenVersion, normalizedCurrent, StringComparison.Ordinal))
            {
                return;
            }

            SaveLocked(state with { LastSeenVersion = normalizedCurrent });
        }
    }

    public StoredReleaseNotes? GetCurrent(string currentVersion)
    {
        if (!TryNormalizeVersion(currentVersion, out var current, out _))
        {
            return null;
        }

        lock (_gate)
        {
            var state = LoadLocked();
            if (state.Current is null || string.IsNullOrWhiteSpace(state.Current.Markdown))
            {
                return null;
            }

            if (!TryNormalizeVersion(state.Current.Version, out var stored, out _))
            {
                return null;
            }

            return VersionComparer.VersionRelease.Compare(stored, current) == 0 ? state.Current : null;
        }
    }

    public void UpdateCurrentTranslation(string currentVersion, string translatedMarkdown)
    {
        if (string.IsNullOrWhiteSpace(translatedMarkdown) ||
            !TryNormalizeVersion(currentVersion, out var current, out _))
        {
            return;
        }

        lock (_gate)
        {
            var state = LoadLocked();
            if (state.Current is null ||
                !TryNormalizeVersion(state.Current.Version, out var stored, out _) ||
                VersionComparer.VersionRelease.Compare(stored, current) != 0)
            {
                return;
            }

            var original = state.Current.OriginalMarkdown ?? state.Current.Markdown;
            if (string.Equals(original, translatedMarkdown, StringComparison.Ordinal))
            {
                return;
            }

            SaveLocked(state with
            {
                Current = state.Current with
                {
                    Markdown = translatedMarkdown,
                    OriginalMarkdown = original
                }
            });
        }
    }

    private static StoredReleaseNotes? ClearIfNotNewer(StoredReleaseNotes? pending, NuGetVersion current)
    {
        if (pending is null)
        {
            return null;
        }

        if (!TryNormalizeVersion(pending.Version, out var pendingVersion, out _))
        {
            return null;
        }

        return VersionComparer.VersionRelease.Compare(pendingVersion, current) > 0 ? pending : null;
    }

    private static bool TryNormalizeVersion(string? raw, out NuGetVersion version, out string normalized)
    {
        version = null!;
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var trimmed = raw.Trim();
        if (trimmed.StartsWith('v') || trimmed.StartsWith('V'))
        {
            trimmed = trimmed[1..];
        }

        if (!NuGetVersion.TryParse(trimmed, out var parsed))
        {
            return false;
        }

        version = parsed;
        normalized = parsed.ToNormalizedString();
        return true;
    }

    private ReleaseNotesState LoadLocked()
    {
        try
        {
            if (!File.Exists(_filePath))
            {
                return new ReleaseNotesState();
            }

            var json = File.ReadAllText(_filePath);
            return JsonSerializer.Deserialize<ReleaseNotesState>(json, JsonOptions) ?? new ReleaseNotesState();
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to read release notes state from {Path}.", _filePath);
            return new ReleaseNotesState();
        }
    }

    private void SaveLocked(ReleaseNotesState state)
    {
        var tempPath = $"{_filePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            var directory = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var json = JsonSerializer.Serialize(state, JsonOptions);
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, _filePath, overwrite: true);
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to persist release notes state to {Path}.", _filePath);
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // Best-effort cleanup of temp file.
            }
        }
    }
}
