using System;
using System.Collections.Generic;
using System.Globalization;
using Avalonia;
using Avalonia.Data.Converters;

namespace Kitopia.Desktop.Converter;

public class WidthAndHeightToRectConverter : IMultiValueConverter
{
    public object Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
    {
        return values is [double width, double height, ..]
            ? new Rect(0, 0, width, height)
            : AvaloniaProperty.UnsetValue;
    }
}