using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Kitopia.Desktop.Controls;

public partial class ModalPromptContent : UserControl
{
    public ModalPromptContent()
    {
        InitializeComponent();
    }

    private void CloseButton_OnClick(object? sender, RoutedEventArgs e)
    {
        (DataContext as ModalPromptViewModel)?.Close();
    }
}
