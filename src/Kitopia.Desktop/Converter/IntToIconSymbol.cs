#region

using System;
using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Data;
using Avalonia.Data.Converters;

#endregion

namespace Kitopia.Desktop.Converter;

public class IntToIconSymbol : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is int symbol && Rune.TryCreate(symbol, out var glyph) ? glyph.ToString() : AvaloniaProperty.UnsetValue;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        BindingOperations.DoNothing;
}