using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia.Data.Converters;

namespace Kitopia.Desktop.Converter.TaskEditor;

public sealed class AutoTriggersCtr : IMultiValueConverter
{
    public object Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture) =>
        values is [IReadOnlyList<string> triggers, string key] && triggers.Contains(key);
}
