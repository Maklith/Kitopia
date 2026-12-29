using Kitopia.Desktop.Abstractions.Shell;
using Microsoft.Extensions.DependencyInjection;
using OpenCvSharp;
using PluginCore;

namespace Kitopia.Desktop.Platform.Windows;

public class ImageTool : IImageTool
{
    public bool SaveImageAndOpenTheFolder(Mat image, string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !SaveImage(image, filePath)) return false;
        ServiceManager.RequiredServices.GetRequiredService<IDesktopShell>().OpenFolderAndSelect(filePath);
        return true;
    }

    public bool SaveImage(Mat image, string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return false;
        try
        {
            return Cv2.ImWrite(filePath, image);
        }
        catch (Exception)
        {
            return false;
        }
       
    }
}
