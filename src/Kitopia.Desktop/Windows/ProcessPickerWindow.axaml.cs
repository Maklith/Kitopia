using System;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Kitopia.Desktop.Features.ViewModel.Windows;

namespace Kitopia.Desktop.Windows;

public partial class ProcessPickerWindow : Window
{
    public ProcessPickerWindow() => InitializeComponent();

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        SearchBox.Focus();
        if (DataContext is ProcessPickerWindowViewModel model) model.RefreshCommand.Execute(null);
    }

    protected override void OnClosed(EventArgs e)
    {
        if (DataContext is ProcessPickerWindowViewModel model) model.RefreshCommand.Cancel();
        base.OnClosed(e);
    }

    private void Toggle_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ProcessPickerNode node } && DataContext is ProcessPickerWindowViewModel model)
            model.Toggle(node);
    }

    private void Row_DoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is Grid { DataContext: ProcessPickerNode node }) Close(node.ProcessName);
    }

    private void Select_Click(object? sender, RoutedEventArgs e)
    {
        if (Results.SelectedItem is ProcessPickerNode selected) Close(selected.ProcessName);
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e) => Close();
}
