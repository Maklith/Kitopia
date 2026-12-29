using System;
using System.Globalization;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Kitopia.Feature.Localization;

namespace Kitopia.Desktop.Converter.SearchWindow;

public class StarBoolToText : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not bool active) return string.Empty;

        return parameter switch
        {
            "Star" => active ? "取消收藏" : Lang.Get("lang.kitopia.favorite"),
            "Pin" => active ? "取消常驻" : "常驻",
            _ => string.Empty
        };
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        BindingOperations.DoNothing;
}