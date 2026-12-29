using System;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Ursa.Controls;

namespace KitopiaEx.ImagePin;

public partial class ImagePin : UrsaWindow
{
    public ImagePin()
    {
        InitializeComponent();
    }

    protected override void OnClosed(EventArgs e)
    {
        // Closed handlers may still hold this window and submit a scenario result.
        if (Content is Avalonia.Controls.Image target)
        {
            Content = null;
            var bitmap = target.Source as Bitmap;
            target.Source = null;
            bitmap?.Dispose();
        }
        base.OnClosed(e);
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        
    }

    private void Image_OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        BeginMoveDrag(e);
    }


    private void Button_OnClick(object? sender, RoutedEventArgs e)
    {
        Topmost = !Topmost;
    }
}