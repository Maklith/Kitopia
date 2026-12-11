using System;
using System.Collections.Generic;
using System.Globalization;
using Avalonia.Data.Converters;
using CommunityToolkit.Mvvm.Messaging;
using Kitopia.Desktop.Features.CustomScenario;
using PluginCore.CustomScenario;
using CustomScenarioModel = Kitopia.Desktop.Features.CustomScenario.CustomScenario;

namespace Kitopia.Desktop.Converter.TaskEditor;

public class AutoTriggersCtr : IValueConverter, IMultiValueConverter
{
    public CustomScenarioModel? CustomScenario;

    public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
    {
        if (values is [CustomScenarioModel customScenario, string key, ..])
        {
            CustomScenario = customScenario;
            return customScenario.AutoTriggers.Contains(key);
        }

        return false;
    }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is CustomScenarioModel customScenario &&
            parameter is KeyValuePair<string, CustomScenarioTriggerInfo> keyValuePair)
        {
            CustomScenario = customScenario;
            return customScenario.AutoTriggers.Contains(keyValuePair.Key);
        }

        return false;
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is bool b &&
            CustomScenario is not null &&
            parameter is KeyValuePair<string, CustomScenarioTriggerInfo> keyValuePair)
        {
            var key = keyValuePair.Key;
            if (b == CustomScenario.AutoTriggers.Contains(key)) return CustomScenario;

            WeakReferenceMessenger.Default.Send(new CustomScenarioChangeMsg
                { Type = 1, Name = key, CustomScenario = CustomScenario });

            if (b)
            {
                CustomScenario.AutoTriggers.Add(key);
            }
            else
            {
                if (CustomScenario.AutoTriggers.Contains(key)) CustomScenario.AutoTriggers.Remove(key);
            }
        }

        return CustomScenario;
    }
}
