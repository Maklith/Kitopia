using System;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Windows.TaskEditors;
using Kitopia.Feature.Avalonia.Localization;

namespace Kitopia.Desktop.Converter.TaskEditor;

public class ScenarioMethodCategoryGroupCtr : IValueConverter
{
    private IDataTemplate? _dataTemplate;

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (parameter is IDataTemplate template)
        {
            _dataTemplate = template;
        }
        else if (parameter is Control control)
        {
            control.TryGetResource("ScenarioMethodNode", null, out var dataTemplate);
            _dataTemplate = dataTemplate as IDataTemplate;
        }

        _dataTemplate ??= new NodeTemplatesSelector { TemplateType = NodeRenderType.View };

        if (value is not ScenarioMethodCategoryGroup group)
        {
            return null;
        }

        var itemsControl = new StackPanel
        {
            Spacing = 6
        };
        Prase(group, itemsControl);

        return itemsControl;
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }

    private void Prase(ScenarioMethodCategoryGroup group, StackPanel itemsControl)
    {
        foreach (var (_, scenarioMethodCategoryGroup) in group.Childrens)
        {
            var expander = new Expander();
            itemsControl.Children.Add(expander);

            expander.Bind(Expander.HeaderProperty, (BindingBase)new LangExtension(
                scenarioMethodCategoryGroup.DisplayName ?? scenarioMethodCategoryGroup.Name).ProvideValue(null!));
            var control = new StackPanel
            {
                Spacing = 6
            };
            expander.Content = control;
            Prase(scenarioMethodCategoryGroup, control);
        }

        foreach (var (_, value) in group.Methods)
        {
            if (_dataTemplate!.Match(value))
            {
                var control = _dataTemplate.Build(value);
                if (control is null) continue;
                control.DataContext = value;
                itemsControl.Children.Add(control);
            }
        }
    }
}
