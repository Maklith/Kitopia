#region

using System;
using System.Globalization;
using Avalonia.Data;
using Avalonia.Data.Converters;

#endregion

namespace Kitopia.Desktop.Converter;

public class ReverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is false;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        BindingOperations.DoNothing;
}