using System;
using System.Globalization;
using System.Threading;
using PluginCore.CustomScenario.Attribute.Scenario;

namespace KitopiaEx.CustomScenarioMethods;

[ScenarioMethodCategory("lang.kitopiaex.utility.time")]
public sealed class CalendarNodes
{
    private static DateTimeOffset ParseDate(string date, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return string.IsNullOrWhiteSpace(date) ? DateTimeOffset.Now : DateTimeOffset.Parse(date, CultureInfo.InvariantCulture);
    }

    [ScenarioMethod("lang.kitopiaex.utility.weekday", "date=lang.kitopiaex.utility.date",
        "ct=lang.kitopiaex.utility.cancellation", "return=lang.kitopiaex.utility.iso_weekday", Id = "time.weekday")]
    public static int Weekday([SelfInput] string date = "", CancellationToken ct = default)
    {
        var day = ParseDate(date, ct).DayOfWeek;
        return day == DayOfWeek.Sunday ? 7 : (int)day;
    }

    [ScenarioMethod("lang.kitopiaex.utility.workday", "date=lang.kitopiaex.utility.date",
        "ct=lang.kitopiaex.utility.cancellation", "return=lang.kitopiaex.utility.result", Id = "time.is-workday")]
    public static bool IsWorkday([SelfInput] string date = "", CancellationToken ct = default) => Weekday(date, ct) <= 5;

    [ScenarioMethod("lang.kitopiaex.utility.to_unix", "date=lang.kitopiaex.utility.date",
        "milliseconds=lang.kitopiaex.utility.use_milliseconds", "ct=lang.kitopiaex.utility.cancellation",
        "return=lang.kitopiaex.utility.unix_timestamp", Id = "time.to-unix")]
    public static double ToUnix([SelfInput] string date = "", [SelfInput] bool milliseconds = false,
        CancellationToken ct = default)
    {
        var instant = ParseDate(date, ct);
        return milliseconds ? instant.ToUnixTimeMilliseconds() : instant.ToUnixTimeSeconds();
    }

    [ScenarioMethod("lang.kitopiaex.utility.from_unix", "timestamp=lang.kitopiaex.utility.unix_timestamp",
        "milliseconds=lang.kitopiaex.utility.use_milliseconds", "utc=lang.kitopiaex.utility.utc",
        "format=lang.kitopiaex.utility.format", "ct=lang.kitopiaex.utility.cancellation",
        "return=lang.kitopiaex.utility.date", Id = "time.from-unix")]
    public static string FromUnix([SelfInput] double timestamp = 0, [SelfInput] bool milliseconds = false,
        [SelfInput] bool utc = true, [SelfInput] string format = "O", CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        // All supported Unix millisecond values are exact integers on the scenario's double ports.
        if (!double.IsInteger(timestamp)) throw new ArgumentOutOfRangeException(nameof(timestamp));
        var value = checked((long)timestamp);
        var instant = milliseconds ? DateTimeOffset.FromUnixTimeMilliseconds(value) : DateTimeOffset.FromUnixTimeSeconds(value);
        return (utc ? instant : instant.ToLocalTime()).ToString(format, CultureInfo.InvariantCulture);
    }

    [ScenarioMethod("lang.kitopiaex.utility.next_time", "time=lang.kitopiaex.utility.clock_time",
        "date=lang.kitopiaex.utility.reference_date", "format=lang.kitopiaex.utility.format",
        "ct=lang.kitopiaex.utility.cancellation", "return=lang.kitopiaex.utility.date", Id = "time.next")]
    public static string NextTime([SelfInput] string time = "09:00", [SelfInput] string date = "",
        [SelfInput] string format = "O", CancellationToken ct = default)
    {
        var reference = ParseDate(date, ct);
        var clock = TimeOnly.ParseExact(time, ["HH:mm", "HH:mm:ss"], CultureInfo.InvariantCulture, DateTimeStyles.None);
        var next = new DateTimeOffset(reference.Date + clock.ToTimeSpan(), reference.Offset);
        if (next <= reference) next = next.AddDays(1);
        return next.ToString(format, CultureInfo.InvariantCulture);
    }
}
