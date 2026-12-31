using Avalonia.Data.Converters;

namespace Kitopia.Desktop.Converter;

// Only the grid needs to observe its available width, not every descendant of the page.
public static class GridColumns
{
    public static readonly FuncValueConverter<double, int> Cards = new(width => width switch
    {
        >= 1420 => 4,
        >= 1060 => 3,
        >= 700 => 2,
        _ => 1
    });

    public static readonly FuncValueConverter<double, int> Statistics = new(width => width switch
    {
        >= 840 => 6,
        >= 440 => 3,
        _ => 2
    });
}
