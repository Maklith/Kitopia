using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Kitopia.Desktop.Features.QuickMenu;
using Kitopia.Desktop.ViewModels;

namespace Kitopia.Desktop.Windows;

internal partial class QuickMenuEditorWindow : Window
{
    private readonly Func<QuickMenuLayout, Task<bool>> _save;
    private readonly QuickMenuEditorViewModel _viewModel;

    internal QuickMenuEditorWindow(QuickMenuEditorViewModel viewModel, Func<QuickMenuLayout, Task<bool>> save)
    {
        _viewModel = viewModel;
        _save = save;
        InitializeComponent();
        DataContext = viewModel;
        Closing += (_, args) => args.Cancel |= _viewModel.IsSaving;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!e.Handled && e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
        }
    }

    private void Cancel_OnClick(object? sender, RoutedEventArgs e) => Close();

    private async void Save_OnClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel.IsSaving) return;
        _viewModel.IsSaving = true;
        try
        {
            if (!await _save(_viewModel.Draft)) return;
        }
        catch (Exception)
        {
            // The config manager has already reported the save error; keep the draft open for retry.
            return;
        }
        finally
        {
            _viewModel.IsSaving = false;
        }
        Close();
    }
}
