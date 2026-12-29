#region

using System;
using System.Collections.Generic;
using System.Globalization;
using Avalonia;
using Avalonia.Data.Converters;

#endregion

namespace Kitopia.Desktop.Converter;

public class DoubleHalfConverter : IMultiValueConverter
{
    public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
    {
        return values is [double total, double offset, ..] ? (total - offset) / 2 : AvaloniaProperty.UnsetValue;
    }
}