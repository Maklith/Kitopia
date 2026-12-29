using System;
using System.Collections.Generic;
using System.Globalization;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Media;
using Kitopia.Desktop.Features.CustomScenario;
using PluginCore;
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
        var type = value is CustomScenarioValue input ? input.SerializeType : value as Type;
        return type is null ? string.Empty : CustomScenarioGlobe.GetTypeNameKey(type.FullName ?? type.Name);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        BindingOperations.DoNothing;
}
