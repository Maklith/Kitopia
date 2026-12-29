#region

using System;
using System.Globalization;
using Avalonia.Data;
using Avalonia.Data.Converters;
using PluginCore;

#endregion

namespace Kitopia.Desktop.Converter.SearchWindow;

public class CanIgnoreCtr : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is FileType.应用程序 or FileType.UWP应用 or FileType.Word文档 or FileType.PPT文档 or
            FileType.Excel文档 or FileType.PDF文档 or FileType.图像 or FileType.文件;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        BindingOperations.DoNothing;
}