using System;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Feature.Avalonia.Localization;

namespace Kitopia.Desktop.Converter.TaskEditor;

public sealed class ScenarioMethodCategoryGroupCtr : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not ScenarioMethodCategoryGroup group || parameter is not IDataTemplate template)
            return null;

        return BuildGroup(group, template);
    }

    private static Control? BuildGroup(ScenarioMethodCategoryGroup group, IDataTemplate template)
    {
        StackPanel? panel = null;
        foreach (var child in group.Childrens.Values)
        {
            panel ??= new StackPanel { Spacing = 6 };
            var expander = new Expander { Content = BuildGroup(child, template) };
            expander.Bind(Expander.HeaderProperty, (BindingBase)new LangExtension(
                child.DisplayName ?? child.Name).ProvideValue(null!));
            panel.Children.Add(expander);
        }

        if (group.Methods.Count > 0)
        {
            var methods = new ItemsControl
            {
                ItemsSource = group.Methods.Values,
                ItemTemplate = template,
                ItemsPanel = new FuncTemplate<Panel>(() => new VirtualizingStackPanel { CacheLength = 0.5 })
            };
            if (panel is null) return methods;
            panel.Children.Add(methods);
        }

        return panel;
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
