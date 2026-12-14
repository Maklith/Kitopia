using System;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Kitopia.Desktop.Features.CustomScenario.ViewModels.TaskEditor;

namespace Kitopia.Desktop.Windows.TaskEditors;

public partial class TaskNodeSearchWindow : Window
{
    public TaskNodeSearchWindow()
    {
        InitializeComponent();
        Opened += (_, _) => SearchBox.Focus();
        Deactivated += (_, _) => Close();
        AddHandler(KeyDownEvent, HandleKey, RoutingStrategies.Tunnel);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (DataContext is TaskNodeSearchViewModel vm) vm.CloseAction = Close;
    }

    private void HandleKey(object? sender, KeyEventArgs e)
    {
        if (DataContext is not TaskNodeSearchViewModel vm || e.KeyModifiers != KeyModifiers.None) return;
        switch (e.Key)
        {
            case Key.Escape:
                Close();
                break;
            case Key.Up or Key.Down when vm.Rows.Count > 0:
                Results.SelectedIndex = Math.Clamp(Results.SelectedIndex + (e.Key == Key.Down ? 1 : -1), 0, vm.Rows.Count - 1);
                Results.ScrollIntoView(Results.SelectedIndex);
                break;
            case Key.Right when vm.SelectedNode?.CanSwitchPort == true &&
                                (!SearchBox.IsFocused || SearchBox.CaretIndex == SearchBox.Text?.Length):
                vm.SelectedNode.NextPort();
                break;
            case Key.Enter:
                vm.ActivateSelection();
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    private void OnResultTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is not TaskNodeSearchViewModel vm || e.Source is not Control source) return;
        if (source is Button || source.FindAncestorOfType<Button>() != null) return;
        var row = source as ListBoxItem ?? source.FindAncestorOfType<ListBoxItem>();
        if (row is null) return;
        vm.SelectedRow = row.DataContext;
        vm.ActivateSelection();
        if (row.DataContext is NodeSearchGroup) SearchBox.Focus();
    }

    private void OnChoosePort(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: NodeSearchItemViewModel item }) Results.SelectedItem = item;
        SearchBox.Focus();
    }

    private void OnSwitchPort(object? sender, RoutedEventArgs e)
    {
        if (DataContext is TaskNodeSearchViewModel vm) vm.SelectedNode?.NextPort();
        SearchBox.Focus();
    }
}
