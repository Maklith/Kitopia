using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Kitopia.Desktop.Features.CustomScenario.ViewModels.TaskEditor;

public sealed partial class ExternalTriggerRuleViewModel : ObservableObject
{
    public enum TriggerKind
    {
        [Description("lang.kitopia.external_trigger.file")] File,
        [Description("lang.kitopia.external_trigger.directory")] Directory,
        [Description("lang.kitopia.external_trigger.process")] Process
    }

    public static TriggerKind[] Kinds { get; } = Enum.GetValues<TriggerKind>();
    internal event Action? Edited;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(PickerGlyph), nameof(PickerLabel))]
    private TriggerKind _kind;
    [ObservableProperty] private string _value = "";

    public string PickerGlyph => Kind switch
    {
        TriggerKind.Directory => "\uf42e",
        TriggerKind.Process => "\uf133",
        _ => "\uf378"
    };

    public string PickerLabel => Kind switch
    {
        TriggerKind.Directory => "lang.kitopia.select_folder",
        TriggerKind.Process => "lang.kitopia.select_process",
        _ => "lang.kitopia.select_file"
    };

    partial void OnKindChanged(TriggerKind value) => Value = string.Empty;

    public string? Trigger { get; private set; }
    public string? ErrorKey { get; private set; }
    public bool HasError => ErrorKey != null;
    public bool PathUnavailable { get; private set; }

    internal ExternalTriggerRuleViewModel(string? trigger = null)
    {
        if (ScenarioExternalTrigger.TryParse(trigger, out var parsed))
        {
            _kind = parsed.Kind switch
            {
                ScenarioExternalTriggerKind.File => TriggerKind.File,
                ScenarioExternalTriggerKind.Directory => TriggerKind.Directory,
                ScenarioExternalTriggerKind.Process => TriggerKind.Process,
                _ => TriggerKind.File
            };
            _value = parsed.Value;
        }
        Refresh();
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is not (nameof(Kind) or nameof(Value))) return;
        Refresh();
        Edited?.Invoke();
    }

    internal void Refresh()
    {
        ErrorKey = null;
        PathUnavailable = false;
        var expectedKind = Kind switch
        {
            TriggerKind.File => ScenarioExternalTriggerKind.File,
            TriggerKind.Directory => ScenarioExternalTriggerKind.Directory,
            TriggerKind.Process => ScenarioExternalTriggerKind.Process,
            _ => throw new ArgumentOutOfRangeException()
        };
        var candidate = ScenarioExternalTrigger.Prefix(expectedKind) + Value.Trim();
        if (!ScenarioExternalTrigger.TryParse(candidate, out var parsed))
        {
            Trigger = candidate;
            ErrorKey = Kind == TriggerKind.Process
                ? "lang.kitopia.external_trigger.invalid_process"
                : "lang.kitopia.external_trigger.invalid_path";
        }
        else
        {
            Trigger = parsed.Trigger;
            PathUnavailable = !ScenarioExternalTrigger.IsWatchable(parsed);
        }
        OnPropertyChanged(nameof(Trigger));
        OnPropertyChanged(nameof(ErrorKey));
        OnPropertyChanged(nameof(HasError));
        OnPropertyChanged(nameof(PathUnavailable));
    }
}
