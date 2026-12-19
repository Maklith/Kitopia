using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Kitopia.Desktop.Features.CustomScenario;

public partial class ScenarioNodeBase
{
    // A function frame is transient; breakpoints and highlighting belong to its canvas definition.
    internal ScenarioNodeBase? DebugSource { get; set; }

    [ObservableProperty, JsonIgnore]
    [property: JsonIgnore]
    private bool _hasBreakpoint;

    [ObservableProperty, JsonIgnore]
    [property: JsonIgnore]
    private bool _breakpointDisabled;

    partial void OnHasBreakpointChanged(bool value)
    {
        if (!value) BreakpointDisabled = false;
    }

    [ObservableProperty, JsonIgnore]
    [property: JsonIgnore]
    private bool _isDebugCurrent;
}
