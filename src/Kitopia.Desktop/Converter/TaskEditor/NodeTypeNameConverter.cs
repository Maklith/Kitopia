using System;
using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;
using PluginCore;
using System.Collections.Generic;
using Kitopia.Desktop.Features.CustomScenario;
using PluginCore.CustomScenario;

namespace Kitopia.Desktop.Converter.TaskEditor;

public class NodeTypeNameConverter : IValueConverter
{
    public static readonly FuncValueConverter<Type, IBrush> PortBrush = new(type =>
        type == typeof(ScreenCaptureResult) ? Brushes.DodgerBlue :
        type == typeof(string) ? Brushes.MediumSeaGreen :
        type == typeof(int) || type == typeof(double) ? Brushes.DarkTurquoise :
        type == typeof(bool) ? Brushes.IndianRed :
        type == typeof(nint) ? Brushes.DarkOrange :
        type == typeof(IReadOnlyList<string>) || type == typeof(string[]) ? Brushes.Goldenrod :
        type == typeof(NodeConnectorClass) ? Brushes.SlateGray : Brushes.MediumPurple);

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is CustomScenarioValue customScenarioInputValue)
            return CustomScenarioGlobe.GetTypeNameKey(customScenarioInputValue.SerializeType.FullName);
        if (value is Type type) return CustomScenarioGlobe.GetTypeNameKey(type.FullName);
        return "";
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return null;
    }
}
