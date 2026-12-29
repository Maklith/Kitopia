using System;
using System.Globalization;
using Avalonia;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Kitopia.Desktop.Features.CustomScenario;
using NodifyM.Avalonia.Controls;
using NodifyM.Avalonia.ViewModelBase;

namespace Kitopia.Desktop;

public class FlowToDirectionConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is ConnectorItem connector
            ? connector.ConnectorType == ConnectorType.Output ? ConnectionDirection.Forward : ConnectionDirection.Backward
            : AvaloniaProperty.UnsetValue;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (targetType != typeof(ConnectorViewModelBase.ConnectorFlow)) return BindingOperations.DoNothing;
        return value switch
        {
            ConnectionDirection.Forward => ConnectorViewModelBase.ConnectorFlow.Output,
            ConnectionDirection.Backward => ConnectorViewModelBase.ConnectorFlow.Input,
            _ => BindingOperations.DoNothing
        };
    }
}