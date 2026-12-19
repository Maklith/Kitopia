using System;
using System.Collections.Generic;
using System.Globalization;
using Avalonia.Data.Converters;
using Kitopia.Desktop.Features.CustomScenario.ViewModels.TaskEditor;

namespace Kitopia.Desktop.Converter.TaskEditor;

public sealed class TriggerOutputVisibilityConverter : IMultiValueConverter
{
    public object Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture) =>
        values is not [string name, false, TaskEditorViewModel.TriggerFields fields, var hotKey] ||
        fields.Includes(name, hotKey is true);
}
