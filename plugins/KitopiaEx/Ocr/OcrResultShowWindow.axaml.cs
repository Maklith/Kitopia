using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media;
using PluginCore.ExMethod;
using PluginCore.Localization;
using PluginCore.Notifications;
using Ursa.Controls;
using Rect = Avalonia.Rect;

namespace KitopiaEx.Ocr;

public partial class OcrResultShowWindow : UrsaWindow
{
    private bool _inSelectMode = false;
    private ScaleTransform _scaleTransform;
    private Point _startPoint;

    public OcrResultShowWindow()
    {
        InitializeComponent();
        _scaleTransform = new ScaleTransform();


        ItemsControl.RenderTransform = _scaleTransform;
        _scaleTransform.ScaleX = 1d;
        _scaleTransform.ScaleY = 1d;
        ItemsControl.RenderTransformOrigin = new RelativePoint(0, 0, RelativeUnit.Absolute);
        Image.SizeChanged += OnSizeChanged;
        Image.PropertyChanged += (sender, args) =>
        {
            if (args.Property == Image.SourceProperty) UpdateImageScale();
        };
    }

    public void UpdateImageScale()
    {
        if (Image.Source is not { } source || source.Size.Width <= 0) return;
        ItemsControl.Width = source.Size.Width;
        ItemsControl.Height = source.Size.Height;
        var scale = Image.Bounds.Width / source.Size.Width;
        _scaleTransform.ScaleX = scale;
        _scaleTransform.ScaleY = scale;
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        UpdateImageScale();
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        Image.SizeChanged -= OnSizeChanged;
    }


    private void OnSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        UpdateImageScale();
    }


    private void InputElement_OnPointerMoved(object? sender, PointerEventArgs e)
    {
        if (ItemsControl.ItemsPanelRoot is not { } panel) return;
        var bottomRight = e.GetPosition(this);
        if (_inSelectMode)
        {
            ClearAllSelected();
            var left = Math.Min(_startPoint.X, bottomRight.X);
            var top = Math.Min(_startPoint.Y, bottomRight.Y);
            var right = Math.Max(_startPoint.X, bottomRight.X);
            var bottom = Math.Max(_startPoint.Y, bottomRight.Y);
            var startPoint = new Point(left, top);
            var endPoint = new Point(right, bottom);
            var controlsInBounds = ControlHelper.GetControlsInBounds(panel, new Rect(startPoint, endPoint));
            foreach (var textBox in controlsInBounds.OfType<AdaptiveTextBox>())
            {
                if (this.TranslatePoint(startPoint, textBox) is { } start &&
                    this.TranslatePoint(endPoint, textBox) is { } end)
                    textBox.SelectText(start, end);
            }
        }
        else
        {
            ClearPointerHover();
            if (this.TranslatePoint(bottomRight, panel) is { } position)
                panel.GetVisualAt<AdaptiveTextBox>(position)?.SetPointerIsHover();
        }
    }

    private void ClearPointerHover()
    {
        foreach (var itemsControlItem in ItemsControl.GetLogicalChildren())
        {
            if (itemsControlItem.LogicalChildren.FirstOrDefault() is AdaptiveTextBox adaptiveTextBox)
            {
                adaptiveTextBox.SetPointerIsNotHover();
            }
        }
    }

    private void ClearAllSelected()
    {
        foreach (var itemsControlItem in ItemsControl.GetLogicalChildren())
        {
            if (itemsControlItem.LogicalChildren.FirstOrDefault() is AdaptiveTextBox adaptiveTextBox)
            {
                adaptiveTextBox.ClearSelection();
            }
        }
    }

    private void InputElement_OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            ClearAllSelected();
            _inSelectMode = true;
            _startPoint = e.GetPosition(this);
        }
    }

    private async void InputElement_OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_inSelectMode)
        {
            return;
        }

        _inSelectMode = false;
        if (ItemsControl.ItemsPanelRoot is not { } panel) return;
        var bottomRight = e.GetPosition(this);
        var left = Math.Min(_startPoint.X, bottomRight.X);
        var top = Math.Min(_startPoint.Y, bottomRight.Y);
        var right = Math.Max(_startPoint.X, bottomRight.X);
        var bottom = Math.Max(_startPoint.Y, bottomRight.Y);
        var startPoint = new Point(left, top);
        var endPoint = new Point(right, bottom);
        var controlsInBounds = ControlHelper.GetControlsInBounds(panel, new Rect(startPoint, endPoint));
        StringBuilder sb = new StringBuilder();
        List<(Point, AdaptiveTextBox)> list = new List<(Point, AdaptiveTextBox)>();
        foreach (var controlsInBound in controlsInBounds)
        {
            AdaptiveTextBox adaptiveTextBox;
            if (controlsInBound is AdaptiveTextBox adaptiveTextBox1)
            {
                adaptiveTextBox = adaptiveTextBox1;
            }
            else
            {
                continue;
            }

            list.Add((adaptiveTextBox.TopLeft, adaptiveTextBox));
        }

        list.Sort((e, a) =>
        {
            if (Math.Abs(e.Item1.Y - a.Item1.Y) > Double.Epsilon)
            {
                return (int)(e.Item1.Y - a.Item1.Y);
            }
            else
                return (int)(e.Item1.X - a.Item1.X);
        });
        foreach (var (point, item2) in list)
        {
            if (item2.SelectedText == "")
            {
                sb.Append(item2.Text);
            }
            else
                sb.Append(item2.SelectedText);

            sb.Append(Environment.NewLine);
        }

        if (sb.Length == 0)
        {
            return;
        }

        var text = sb.ToString();
        ClearAllSelected();
        try
        {
            if (Clipboard is not { } clipboard)
                throw new InvalidOperationException(Lang.Get("lang.kitopiaex.utility.clipboard_unavailable"));
            await clipboard.SetTextAsync(text);
        }
        catch (Exception exception)
        {
            await Host.NotifyAsync(Lang.Get("lang.kitopiaex.unable_to_copy_text_to_clipboard"), exception.Message,
                NotificationSeverity.Error);
            return;
        }
        await Host.NotifyAsync(Lang.Get("lang.kitopiaex.copied"), text, NotificationSeverity.Success);
    }

    private void InputElement_OnPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        _inSelectMode = false;
        ClearPointerHover();
    }

    private void InputElement_OnPointerExited(object? sender, PointerEventArgs e)
    {
    }

    private void Button_OnClick(object? sender, RoutedEventArgs e)
    {
        Topmost = !Topmost;
    }
}