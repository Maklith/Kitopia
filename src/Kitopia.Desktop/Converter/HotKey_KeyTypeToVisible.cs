using System;
using System.Globalization;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Kitopia.Desktop.Controls;

namespace Kitopia.Desktop.Converter;

public class HotKey_KeyTypeToVisible : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var digits = value switch
        {
            HotKeyShow.KeyTypeE keyType => (int)keyType,
            int number => number,
            _ => -1
        };
        if (digits < 0 || !int.TryParse(digits.ToString(CultureInfo.InvariantCulture), NumberStyles.BinaryNumber,
                CultureInfo.InvariantCulture, out var i)) return false;

        switch (parameter)
        {
            case "Ctrl":
                return (i & (1 << 3)) != 0;
            case "Shift":
                return (i & (1 << 2)) != 0;
            case "Alt":
                return (i & (1 << 1)) != 0;
            case "Win":
                return (i & 1) != 0;
            case "None":
                return i == 0;
            case "KeyName":
                return i != 0;
            default:
                return false;
        }
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        BindingOperations.DoNothing;
}