using Kitopia.Desktop.Platform.Windows.ScreenCapture;

namespace KitopiaTest;

[TestClass]
[DoNotParallelize]
public sealed class ScreenCapturePreviewWindowsTests
{
    [TestMethod]
    [TestCategory("WindowsIntegration")]
    public void CopyPreview_AfterFailedReadback_CapturesAgainWithoutOverwritingPadding()
    {
        if (Environment.GetEnvironmentVariable("KITOPIA_RUN_WGC_PREVIEW_TESTS") != "1")
            Assert.Inconclusive("Requires a Windows desktop with WGC enabled. Set KITOPIA_RUN_WGC_PREVIEW_TESTS=1 to capture the first monitor in memory.");

        var screen = new ScreenCaptureByWgc().GetAllScreenInfo().First();
        var bounds = screen.ScreenInfo!.Value;
        var rowBytes = checked(bounds.Width * 4);
        var stride = checked(rowBytes + 16);
        var buffer = new byte[checked(stride * bounds.Height)];

        Capture();
        Capture();
        Assert.ThrowsExactly<ArgumentException>(() => ScreenCaptureByWgc.CopyPreview(screen, buffer, rowBytes - 1));
        Capture();

        void Capture()
        {
            buffer.AsSpan().Fill(0x51);
            ScreenCaptureByWgc.CopyPreview(screen, buffer, stride);
            for (var y = 0; y < bounds.Height; y++)
            {
                var row = buffer.AsSpan(y * stride, stride);
                Assert.IsTrue(row[..rowBytes].ContainsAnyExcept((byte)0x51));
                Assert.IsFalse(row[rowBytes..].ContainsAnyExcept((byte)0x51));
            }
        }
    }
}
