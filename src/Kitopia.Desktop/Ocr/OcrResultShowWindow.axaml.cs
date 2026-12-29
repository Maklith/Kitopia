using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using Kitopia.Feature.Localization;
using Kitopia.Desktop.Features.Ocr;
using Kitopia.Desktop.Features.Services;
using Kitopia.Desktop.Features.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using OpenCvSharp;
using PluginCore;
using PluginCore.ExMethod;
using Ursa.Controls;
using Point = Avalonia.Point;
using Rect = Avalonia.Rect;

namespace Kitopia.Desktop.Ocr;

public partial class OcrResultShowWindow : UrsaWindow, IOcrResultWindow
{
    private readonly ScaleTransform _scaleTransform = new();
    private bool _inSelectMode;
    private Point _startPoint;

    public OcrResultShowWindow()
    {
        InitializeComponent();
        Closed += (_, _) => (Image.Source as IDisposable)?.Dispose();
        ItemsControl.RenderTransform = _scaleTransform;
        ItemsControl.RenderTransformOrigin = new RelativePoint(0, 0, RelativeUnit.Absolute);
        Image.SizeChanged += OnSizeChanged;
        Image.PropertyChanged += (_, args) =>
        {
            if (args.Property == Image.SourceProperty)
                UpdateImageScale();
        };
    }

    void IOcrResultWindow.Show(Mat image, IReadOnlyList<OcrTextRegion> regions)
    {
        using var converted = new Mat();
        if (image.Type() == MatType.CV_8UC3 || image.Type() == MatType.CV_8UC1)
            Cv2.CvtColor(image, converted, image.Channels() == 1 ? ColorConversionCodes.GRAY2BGRA : ColorConversionCodes.BGR2BGRA);
        else if (image.Type() != MatType.CV_8UC4)
            throw new ArgumentException(nameof(image));
        else if (!image.IsContinuous())
            image.CopyTo(converted);
        Image.Source = (converted.Empty() ? image : converted).ToAWriteableBitmap();
        ItemsControl.ItemsSource = regions.Select(region => new OcrResult(
            region.Text,
            new Point(region.Left, region.Top),
            new Point(region.Left + region.Width, region.Top + region.Height))).ToArray();
        UpdateImageScale();
        Show();
    }

    private static Task ShowToastAsync(string title, string message, NotificationType type) =>
        ServiceManager.Services?.GetService<PluginCore.Notifications.INotificationService>()?.NotifyAsync(
            title,
            message,
            type switch
            {
                NotificationType.Success => PluginCore.Notifications.NotificationSeverity.Success,
                NotificationType.Warning => PluginCore.Notifications.NotificationSeverity.Warning,
                NotificationType.Error => PluginCore.Notifications.NotificationSeverity.Error,
                _ => PluginCore.Notifications.NotificationSeverity.Info
            }) ?? Task.CompletedTask;

    public void UpdateImageScale()
    {
        if (Image.Source is null || Image.Source.Size.Width <= 0)
            return;

        ItemsControl.Width = Image.Source.Size.Width;
        ItemsControl.Height = Image.Source.Size.Height;
        var scale = Image.Bounds.Size.Width / Image.Source.Size.Width;
        _scaleTransform.ScaleX = scale;
        _scaleTransform.ScaleY = scale;
    }

    private void OnSizeChanged(object? sender, SizeChangedEventArgs e) => UpdateImageScale();

    private void InputElement_OnPointerMoved(object? sender, PointerEventArgs e)
    {
        var end = e.GetPosition(this);
        if (_inSelectMode)
        {
            ClearAllSelected();
            SelectInBounds(new Rect(
                new Point(Math.Min(_startPoint.X, end.X), Math.Min(_startPoint.Y, end.Y)),
                new Point(Math.Max(_startPoint.X, end.X), Math.Max(_startPoint.Y, end.Y))));
            return;
        }

        if (ItemsControl.ItemsPanelRoot is not { } panel || this.TranslatePoint(end, panel) is not { } point)
            return;

        var textBox = panel.GetVisualAt<AdaptiveTextBox>(point);
        ClearPointerHover();
        textBox?.SetPointerIsHover();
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
            return;

        _inSelectMode = false;
        if (ItemsControl.ItemsPanelRoot is not { } panel) return;
        var end = e.GetPosition(this);
        var bounds = new Rect(
            new Point(Math.Min(_startPoint.X, end.X), Math.Min(_startPoint.Y, end.Y)),
            new Point(Math.Max(_startPoint.X, end.X), Math.Max(_startPoint.Y, end.Y)));
        var selected = ControlHelper.GetControlsInBounds(panel, bounds)
            .OfType<AdaptiveTextBox>()
            .OrderBy(box => box.TopLeft.Y)
            .ThenBy(box => box.TopLeft.X)
            .ToArray();
        var text = string.Join(Environment.NewLine,
            selected.Select(box => string.IsNullOrEmpty(box.SelectedText) ? box.Text : box.SelectedText));
        ClearAllSelected();
        if (string.IsNullOrEmpty(text)) return;
        try
        {
            if (Clipboard is not { } clipboard) throw new InvalidOperationException("Clipboard unavailable.");
            await clipboard.SetTextAsync(text);
        }
        catch (Exception exception)
        {
            LogManager.Logger.Warning(exception, "Failed to copy OCR text");
            await ShowToastAsync(Lang.Get("lang.kitopia.error"), Lang.Get("lang.kitopia.unable_to_copy_to_clipboard"), NotificationType.Error);
            return;
        }
        await ShowToastAsync(Lang.Get("lang.kitopia.copied_successfully"), text, NotificationType.Information);
    }

    private void SelectInBounds(Rect bounds)
    {
        if (ItemsControl.ItemsPanelRoot is not { } panel) return;
        foreach (var textBox in ControlHelper.GetControlsInBounds(panel, bounds).OfType<AdaptiveTextBox>())
        {
            var start = this.TranslatePoint(bounds.TopLeft, textBox);
            var end = this.TranslatePoint(bounds.BottomRight, textBox);
            if (start is { } startPoint && end is { } endPoint)
                textBox.SelectText(startPoint, endPoint);
        }
    }

    private void ClearPointerHover()
    {
        foreach (var textBox in ItemsControl.GetLogicalChildren()
                     .SelectMany(item => item.LogicalChildren.OfType<AdaptiveTextBox>()))
            textBox.SetPointerIsNotHover();
    }

    private void ClearAllSelected()
    {
        foreach (var textBox in ItemsControl.GetLogicalChildren()
                     .SelectMany(item => item.LogicalChildren.OfType<AdaptiveTextBox>()))
            textBox.ClearSelection();
    }

    private void InputElement_OnPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e) => ClearPointerHover();

    private void Button_OnClick(object? sender, RoutedEventArgs e) => Topmost = !Topmost;
}
