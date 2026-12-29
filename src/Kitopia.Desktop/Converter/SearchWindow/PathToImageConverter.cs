#region

using System;
using System.Collections.Generic;
using System.Globalization;
using Avalonia;
using Avalonia.Data.Converters;
using Kitopia.Desktop.Features.CustomScenario.ViewModels.TaskEditor;
using Kitopia.Desktop.Features.Search;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using CustomScenarioModel = Kitopia.Desktop.Features.CustomScenario.CustomScenario;

#endregion

namespace Kitopia.Desktop.Converter.SearchWindow;

public partial class PathToImageConverter : IMultiValueConverter
{
    public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
    {
        if (values.Count == 0) return AvaloniaProperty.UnsetValue;
        if (values[0] is { } icon) return icon;
        if (values.Count < 2 || values[1] == AvaloniaProperty.UnsetValue) return AvaloniaProperty.UnsetValue;

        var dataContext = values[1];
        if (dataContext is SearchViewItem searchViewItem)
        {
            if (searchViewItem is { Icon: null })
            {
                ServiceManager.Services?.GetService<IAppToolService>()?.LoadIcon(searchViewItem);
                return searchViewItem.Icon;
            }

            return searchViewItem.FileType is FileType.命令 or FileType.便签 or FileType.数学运算 or
                FileType.剪贴板图像 or FileType.None ? null : searchViewItem.Icon;
        }

        var scenario = dataContext is TaskEditorViewModel editor ? editor.Scenario : dataContext as CustomScenarioModel;
        if (scenario is { Icon: null })
            ServiceManager.Services?.GetService<IAppToolService>()?.LoadIcon(scenario);
        return scenario?.Icon;
    }
}
