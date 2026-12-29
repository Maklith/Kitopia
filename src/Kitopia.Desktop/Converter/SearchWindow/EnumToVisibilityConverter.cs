#region

using System;
using System.Globalization;
using Avalonia.Data;
using Avalonia.Data.Converters;
using PluginCore;

#endregion

namespace Kitopia.Desktop.Converter.SearchWindow;

public class EnumToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not FileType type) return false;

        return parameter switch
        {
            "RunAsAdmin" => type is FileType.应用程序 or FileType.命令 or FileType.UWP应用,
            "Folder" or "Console" => type is FileType.应用程序 or FileType.Word文档 or FileType.PPT文档 or
                FileType.Excel文档 or FileType.PDF文档 or FileType.图像 or FileType.文件 ||
                parameter is "Console" && type == FileType.文件夹,
            "Star" => type is FileType.应用程序 or FileType.文件 or FileType.文件夹,
            "Pin" => type is not (FileType.剪贴板图像 or FileType.数学运算),
            _ => false
        };
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        BindingOperations.DoNothing;
}