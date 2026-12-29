#region

using System;
using System.Collections.Generic;
using System.Globalization;
using Avalonia;
using Avalonia.Data;
using Avalonia.Data.Converters;

#endregion

namespace Kitopia.Desktop.Converter;

public class IfNullVisibilityHidden : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value != AvaloniaProperty.UnsetValue && value is not (null or "" or List<string> { Count: 0 });

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        BindingOperations.DoNothing;
}