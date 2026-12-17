using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Cronos;

namespace Kitopia.Desktop.Features.CustomScenario;

public sealed class ScenarioSchedule
{
    private readonly CronExpression? _cron;
    private readonly DateTimeOffset _start;
    private readonly int _interval;

    private ScenarioSchedule(CronExpression cron) => _cron = cron;

    private ScenarioSchedule(DateTimeOffset start, int interval = 0) => (_start, _interval) = (start, interval);

    internal static bool IsReserved(string? trigger) => trigger != null &&
        (trigger.StartsWith("cron:", StringComparison.Ordinal) || trigger.StartsWith("once:", StringComparison.Ordinal) ||
         trigger.StartsWith("interval:", StringComparison.Ordinal));

    public static bool TryParse(string trigger, [NotNullWhen(true)] out ScenarioSchedule? schedule)
    {
        schedule = null;
        if (!IsReserved(trigger) || trigger.Length > 512 || trigger.Any(char.IsControl)) return false;

        if (trigger.StartsWith("cron:", StringComparison.Ordinal))
        {
            var expression = trigger[5..].Trim();
            // Standard also accepts macros. Only expose five explicit fields, without seeded jitter.
            if (expression.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length != 5 ||
                expression.StartsWith("@", StringComparison.Ordinal)) return false;
            try
            {
                if (!CronExpression.TryParse(expression, CronFormat.Standard, out var cron)) return false;
                schedule = new ScenarioSchedule(cron);
            }
            catch (MissingSeedException) { return false; }
        }
        else if (trigger.StartsWith("once:", StringComparison.Ordinal))
        {
            if (!DateTime.TryParseExact(trigger.AsSpan(5), "yyyy-MM-ddTHH:mm", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var local) || TimeZoneInfo.Local.IsInvalidTime(local)) return false;
            var offset = TimeZoneInfo.Local.GetUtcOffset(local);
            if (local.Ticks - offset.Ticks < 0 || local.Ticks - offset.Ticks > DateTime.MaxValue.Ticks) return false;
            schedule = new ScenarioSchedule(new DateTimeOffset(local, offset));
        }
        else
        {
            var fields = trigger.AsSpan(9);
            var separator = fields.IndexOf(":");
            if (separator < 1 || !int.TryParse(fields[..separator], NumberStyles.None, CultureInfo.InvariantCulture,
                    out var interval) || interval <= 0 ||
                !long.TryParse(fields[(separator + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture,
                    out var start) || start < DateTimeOffset.MinValue.ToUnixTimeSeconds() / 60 ||
                start > DateTimeOffset.MaxValue.ToUnixTimeSeconds() / 60) return false;
            schedule = new ScenarioSchedule(DateTimeOffset.FromUnixTimeSeconds(start * 60), interval);
        }
        return true;
    }

    /// <summary>Returns at most count local occurrences, strictly after the supplied instant.</summary>
    public IEnumerable<DateTimeOffset> Next(DateTimeOffset after, int count)
    {
        for (var i = 0; i < count && after < DateTimeOffset.MaxValue; i++)
        {
            if (_cron != null)
            {
                if (_cron.GetNextOccurrence(after, TimeZoneInfo.Local) is not { } next) yield break;
                after = next;
            }
            else if (after < _start) after = _start;
            else
            {
                if (_interval == 0) yield break;
                var period = (long)_interval * TimeSpan.TicksPerMinute;
                var ticks = period - (after - _start).Ticks % period;
                after = after.ToUniversalTime();
                if (ticks > DateTimeOffset.MaxValue.UtcTicks - after.UtcTicks) yield break;
                after = after.AddTicks(ticks);
            }
            yield return after.ToLocalTime();
        }
    }
}
