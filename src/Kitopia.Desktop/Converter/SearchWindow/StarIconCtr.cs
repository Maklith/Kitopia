using System;
using System.Globalization;
using Avalonia;
using Avalonia.Data;
using Avalonia.Data.Converters;

namespace Kitopia.Desktop.Converter.SearchWindow;

public class StarIconCtr : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not bool isStar) return AvaloniaProperty.UnsetValue;
        if (parameter is "F") return isStar ? "\uF718" : "\uF713";

        return parameter is "FM" && Application.Current is { } app &&
               app.TryGetResource(isStar ? "FluentFontFilled" : "FluentFont", null, out var font)
            ? font
            : AvaloniaProperty.UnsetValue;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        BindingOperations.DoNothing;
}