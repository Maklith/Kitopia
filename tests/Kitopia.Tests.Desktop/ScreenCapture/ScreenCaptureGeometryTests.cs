using Kitopia.Desktop.Platform.Windows.ScreenCapture;
using Kitopia.Desktop.Windows;
using AvaloniaRect = Avalonia.Rect;
using PluginRect = PluginCore.Rect;

namespace KitopiaTest;

[TestClass]
public sealed class ScreenCaptureGeometryTests
{
    [TestMethod]
    public void GetDisplayRectForContentRect_ExpandsByChromeInset()
    {
        var contentRect = new AvaloniaRect(100, 50, 300, 200);

        var displayRect = ScreenCaptureSelectionGeometry.GetDisplayRectForContentRect(contentRect);

        Assert.AreEqual(new AvaloniaRect(96, 46, 308, 208), displayRect);
    }

    [TestMethod]
    public void GetContentRectForDisplayRect_ReversesExpandedDisplayRect()
    {
        var displayRect = new AvaloniaRect(96, 46, 308, 208);

        var contentRect = ScreenCaptureSelectionGeometry.GetContentRectForDisplayRect(displayRect);

        Assert.AreEqual(new AvaloniaRect(100, 50, 300, 200), contentRect);
    }

    [TestMethod]
    public void GetVisibleWindowRectForSelection_UsesExtendedFrameBoundsWhenAvailable()
    {
        var getWindowRect = new PluginRect(92, 100, 416, 308);
        var extendedFrameRect = new PluginRect(100, 100, 400, 300);
        var screenRect = new PluginRect(0, 0, 1920, 1080);

        var result = ScreenCaptureInfoEx.GetVisibleWindowRectForSelection(getWindowRect, extendedFrameRect, screenRect);

        Assert.AreEqual(extendedFrameRect, result);
    }

    [TestMethod]
    public void GetVisibleWindowRectForSelection_FallsBackToGetWindowRectWhenExtendedFrameMissing()
    {
        var getWindowRect = new PluginRect(92, 100, 416, 308);
        var screenRect = new PluginRect(0, 0, 1920, 1080);

        var result = ScreenCaptureInfoEx.GetVisibleWindowRectForSelection(getWindowRect, null, screenRect);

        Assert.AreEqual(getWindowRect, result);
    }
}
