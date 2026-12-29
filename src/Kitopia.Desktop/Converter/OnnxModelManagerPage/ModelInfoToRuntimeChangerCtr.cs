using System;
using System.Collections.Generic;
using System.Globalization;
using Avalonia.Data.Converters;

namespace Kitopia.Desktop.Converter.OnnxModelManagerPage;

public class ModelInfoToRuntimeChangerCtr : IMultiValueConverter
{
    public object Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture) =>
        values is [string current, string runtime, ..] && current == runtime;
}