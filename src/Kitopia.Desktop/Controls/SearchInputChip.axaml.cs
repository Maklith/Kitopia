using System;
using System.ComponentModel;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Kitopia.Desktop.Features.Search;
using Kitopia.Desktop.Features.Services;
using Kitopia.Feature.Localization;
using Microsoft.Extensions.DependencyInjection;
using OpenCvSharp;
using PluginCore;
using PluginCore.ExMethod;
using PluginCore.SearchWindow.InputData;

namespace Kitopia.Desktop.Controls;

public partial class SearchInputChip : UserControl
{
    private InputData? _input;
    private WriteableBitmap? _thumbnail;
    private Bitmap? _fileIcon;
    private int _iconRequestVersion;

    public SearchInputChip()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (this.IsAttachedToVisualTree()) BindInput();
        };
        AttachedToVisualTree += (_, _) =>
        {
            Lang.Current.PropertyChanged += LanguageChanged;
            BindInput();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            Lang.Current.PropertyChanged -= LanguageChanged;
            if (_input is not null) _input.PropertyChanged -= InputChanged;
            _input = null;
            _iconRequestVersion++;
            Thumbnail.Source = null;
            _thumbnail?.Dispose();
            _thumbnail = null;
            ClearFileIcon();
        };
    }

    private void BindInput()
    {
        if (_input is not null) _input.PropertyChanged -= InputChanged;
        _input = DataContext as InputData;
        if (_input is not null) _input.PropertyChanged += InputChanged;
        UpdateContent();
    }

    private void InputChanged(object? sender, PropertyChangedEventArgs e) => UpdateContent();

    private void LanguageChanged(object? sender, PropertyChangedEventArgs e) => UpdateRemovalName();

    private void UpdateRemovalName()
    {
        var target = _input?.Data is string path ? path : _input is null ? string.Empty : Lang.Get(_input.InputType);
        AutomationProperties.SetName(RemoveInputButton, $"{Lang.Get("lang.kitopia.remove")}: {target}");
    }

    private void ClearFileIcon()
    {
        FileIcon.Source = null;
        _fileIcon?.Dispose();
        _fileIcon = null;
    }

    private void UpdateContent()
    {
        UpdateRemovalName();
        _iconRequestVersion++;
        var iconRequestVersion = _iconRequestVersion;
        Thumbnail.Source = null;
        _thumbnail?.Dispose();
        _thumbnail = null;
        ClearFileIcon();
        ToolTip.SetTip(ChipSurface, null);
        ContentIcon.IsVisible = true;
        ContentIcon.Glyph = _input?.InputType switch
        {
            InputType.图像 => "\uE91B",
            InputType.文件 => "\uE8A5",
            InputType.目录 => "\uE8B7",
            InputType.网址 => "\uE774",
            _ => "\uE8D2"
        };

        if (_input?.InputType is (InputType.文件 or InputType.目录) && _input.Data is string path)
        {
            ToolTip.SetTip(ChipSurface, path);
            ServiceManager.Services.GetService<IAppToolService>()?.LoadIcon(path, icon =>
            {
                if (iconRequestVersion != _iconRequestVersion || !this.IsAttachedToVisualTree())
                {
                    icon?.Dispose();
                    return;
                }
                _fileIcon = icon;
                FileIcon.Source = icon;
                ContentIcon.IsVisible = icon is null;
            });
        }
        else if (_input?.InputType == InputType.图像 && _input.Data is Mat image && !image.IsDisposed && !image.Empty())
        {
            var scale = Math.Min(1, 48d / Math.Max(image.Width, image.Height));
            using var small = new Mat();
            Cv2.Resize(image, small, new Size(Math.Max(1, (int)(image.Width * scale)), Math.Max(1, (int)(image.Height * scale))));
            if (small.Channels() == 3) Cv2.CvtColor(small, small, ColorConversionCodes.BGR2BGRA);
            else if (small.Channels() == 1) Cv2.CvtColor(small, small, ColorConversionCodes.GRAY2BGRA);
            _thumbnail = small.ToAWriteableBitmap();
            Thumbnail.Source = _thumbnail;
            ContentIcon.IsVisible = false;
        }
    }
}
