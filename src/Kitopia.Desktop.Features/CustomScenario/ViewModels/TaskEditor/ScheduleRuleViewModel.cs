using System.ComponentModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Kitopia.Desktop.Features.CustomScenario.ViewModels.TaskEditor;

public sealed partial class ScheduleRuleViewModel : ObservableObject
{
    public enum Frequency
    {
        [Description("lang.kitopia.schedule.once")] Once,
        [Description("lang.kitopia.schedule.interval")] Interval,
        [Description("lang.kitopia.schedule.daily")] Daily,
        [Description("lang.kitopia.schedule.weekly")] Weekly,
        [Description("lang.kitopia.schedule.monthly")] Monthly,
        [Description("lang.kitopia.schedule.cron")] Cron
    }

    public static Frequency[] Frequencies { get; } = Enum.GetValues<Frequency>();
    public static int[] MonthDays { get; } = Enumerable.Range(1, 31).ToArray();
    private const string LocalFormat = "yyyy-MM-ddTHH:mm";
    private readonly DateTimeOffset? _intervalStart;
    internal string? SavedTrigger { get; set; }
    internal event Action? Edited;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(UsesDate), nameof(IsInterval), nameof(IsWeekly),
        nameof(IsMonthly), nameof(IsCron))]
    private Frequency _mode;
    [ObservableProperty] private DateTimeOffset? _date;
    [ObservableProperty] private TimeSpan? _time;
    [ObservableProperty] private string _minutes = "30";
    [ObservableProperty] private int _weekDay = 1;
    [ObservableProperty] private int _monthDay = 1;
    [ObservableProperty] private string _cron = "0 9 * * *";

    public bool UsesDate => Mode is Frequency.Once or Frequency.Interval;
    public bool IsInterval => Mode == Frequency.Interval;
    public bool IsWeekly => Mode == Frequency.Weekly;
    public bool IsMonthly => Mode == Frequency.Monthly;
    public bool IsCron => Mode == Frequency.Cron;
    public string? Trigger { get; private set; }
    public string? ErrorKey { get; private set; }
    public string Preview { get; private set; } = "";
    public bool HasError => ErrorKey != null;
    public bool HasPreview => Preview.Length != 0;
    public bool NoUpcoming => !HasError && !HasPreview;

    internal ScheduleRuleViewModel(string? trigger = null)
    {
        SavedTrigger = trigger;
        var start = DateTimeOffset.Now.AddMinutes(5).ToLocalTime();
        if (trigger?.StartsWith("cron:", StringComparison.Ordinal) == true)
        {
            _cron = trigger[5..];
            _mode = Frequency.Cron;
            if (_cron.Split(" ") is [var minute, var hour, var day, "*", var weekday] &&
                int.TryParse(minute, out var m) && m is >= 0 and < 60 &&
                int.TryParse(hour, out var h) && h is >= 0 and < 24 &&
                minute == m.ToString(CultureInfo.InvariantCulture) && hour == h.ToString(CultureInfo.InvariantCulture))
            {
                if (day == "*" && weekday == "*") _mode = Frequency.Daily;
                else if (day == "*" && weekday.Length == 1 && int.TryParse(weekday, out var w) && w is >= 0 and <= 6)
                {
                    _mode = Frequency.Weekly;
                    _weekDay = w;
                }
                else if (weekday == "*" && int.TryParse(day, out var d) && d is >= 1 and <= 31 &&
                         day == d.ToString(CultureInfo.InvariantCulture))
                {
                    _mode = Frequency.Monthly;
                    _monthDay = d;
                }
                if (_mode != Frequency.Cron) _time = new TimeSpan(h, m, 0);
            }
        }
        else if (trigger?.StartsWith("interval:", StringComparison.Ordinal) == true)
        {
            _mode = Frequency.Interval;
            var fields = trigger.Split(":");
            _minutes = fields[1];
            if (ScenarioSchedule.TryParse(trigger, out _) && long.TryParse(fields[2], NumberStyles.AllowLeadingSign,
                    CultureInfo.InvariantCulture, out var epochMinute))
                _intervalStart = start = DateTimeOffset.FromUnixTimeSeconds(epochMinute * 60).ToLocalTime();
            else _minutes = "";
        }
        else if (trigger != null)
        {
            if (ScenarioSchedule.TryParse(trigger, out _) && DateTime.TryParseExact(trigger[5..], LocalFormat,
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var local)) start = new DateTimeOffset(local);
            else start = default;
        }
        _date = start == default ? null : start;
        _time ??= new TimeSpan(start.Hour, start.Minute, 0);
        Trigger = trigger ?? BuildTrigger();
        Refresh();
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is not (nameof(Mode) or nameof(Date) or nameof(Time) or nameof(Minutes) or
            nameof(WeekDay) or nameof(MonthDay) or nameof(Cron))) return;
        Trigger = BuildTrigger();
        Refresh();
        Edited?.Invoke();
    }

    private string? BuildTrigger()
    {
        if (IsCron) return "cron:" + Cron?.Trim();
        if (Time is not { } time) return null;
        if (!UsesDate)
        {
            var day = IsMonthly ? MonthDay.ToString(CultureInfo.InvariantCulture) : "*";
            var weekday = IsWeekly ? WeekDay.ToString(CultureInfo.InvariantCulture) : "*";
            return FormattableString.Invariant($"cron:{time.Minutes} {time.Hours} {day} * {weekday}");
        }

        if (Date is not { } date) return null;
        var local = date.Date + time;
        if (TimeZoneInfo.Local.IsInvalidTime(local)) return null;
        if (!IsInterval) return "once:" + local.ToString(LocalFormat, CultureInfo.InvariantCulture);
        if (!int.TryParse(Minutes, NumberStyles.None, CultureInfo.InvariantCulture, out var minutes) || minutes <= 0)
            return null;
        // Preserve which occurrence of a repeated local minute the saved interval used.
        var start = _intervalStart is { } original && original.DateTime == local ? original : new DateTimeOffset(local);
        return FormattableString.Invariant($"interval:{minutes}:{start.ToUnixTimeSeconds() / 60}");
    }

    [RelayCommand]
    internal void Refresh()
    {
        Preview = "";
        ErrorKey = null;
        if (Trigger != null && ScenarioSchedule.TryParse(Trigger, out var schedule))
        {
            Preview = string.Join(Environment.NewLine, schedule.Next(DateTimeOffset.Now, 5)
                .Select(value => value.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)));
            if (!HasPreview && Mode == Frequency.Once && Trigger != SavedTrigger)
                ErrorKey = "lang.kitopia.schedule.future_required";
        }
        else ErrorKey = IsCron ? "lang.kitopia.schedule.invalid_cron" : IsInterval ?
            "lang.kitopia.schedule.invalid_interval" : "lang.kitopia.schedule.invalid_time";

        OnPropertyChanged(nameof(Preview));
        OnPropertyChanged(nameof(HasPreview));
        OnPropertyChanged(nameof(ErrorKey));
        OnPropertyChanged(nameof(HasError));
        OnPropertyChanged(nameof(NoUpcoming));
    }
}
