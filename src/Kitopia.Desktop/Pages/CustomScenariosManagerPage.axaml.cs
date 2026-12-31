#region

#endregion

using Avalonia.Controls;
using Avalonia.Interactivity;
using Kitopia.Desktop.Features.CustomScenario;

namespace Kitopia.Desktop.Pages;

public partial class CustomScenariosManagerPage : UserControl
{
    public CustomScenariosManagerPage()
    {
        InitializeComponent();
    }

    private void OnHeaderSizeChanged(object? sender, SizeChangedEventArgs e) =>
        ScenarioToolbar.Classes.Set("compact", e.NewSize.Width <= 510);

    private void Button_OnClick(object? sender, RoutedEventArgs e)
    {
        ScenarioMethodCategoryGroup.RootScenarioMethodCategoryGroup.RemoveMethodsByPluginName("Kitopia_KitopiaEx");
    }
}