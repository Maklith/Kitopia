#if WINDOWS
using System.Diagnostics;
using Kitopia.Desktop.Platform.Windows.ScreenCapture;
using OpenCvSharp;

namespace KitopiaTest;

[TestClass]
public sealed class RecordingFfmpegProcessTests
{
    [TestMethod]
    [DataRow(15)]
    [DataRow(30)]
    [DataRow(60)]
    public void FrameSlot_FractionalTicks_DoNotAccumulateDriftOrRoundUpEarly(int fps)
    {
        var boundary = TimeSpan.FromHours(6);
        var before = boundary - TimeSpan.FromTicks(1);
        Assert.AreEqual(21600L * fps - 1, ScreenRecordingEncoder.FrameSlot(before, fps));
        Assert.AreEqual(21600L * fps, ScreenRecordingEncoder.FrameSlot(boundary, fps));
        Assert.AreEqual(0L, ScreenRecordingEncoder.FrameSlot(TimeSpan.FromTicks(TimeSpan.TicksPerSecond / fps), fps));
        Assert.AreEqual(1L, ScreenRecordingEncoder.FrameSlot(TimeSpan.FromTicks(TimeSpan.TicksPerSecond / fps + 1), fps));
    }

    [TestMethod]
    public void PrepareCpuFrame_ExactSize_RetainsOwnedReadbackWithoutCopying()
    {
        var readback = new Mat(2, 4, MatType.CV_8UC4, Scalar.All(42));
        using var frame = ScreenRecordingEncoder.PrepareCpuFrame(readback, 4, 2);
        Assert.AreSame(readback, frame);
        Assert.AreEqual(new Vec4b(42, 42, 42, 42), frame.At<Vec4b>(1, 3));
    }

    [TestMethod]
    [DataRow(3, 1)]
    [DataRow(8, 4)]
    public void PrepareCpuFrame_SizeChanged_ReleasesInputAndPreservesEdgePixels(int width, int height)
    {
        var readback = new Mat(height, width, MatType.CV_8UC4, Scalar.All(0));
        using (var edge = readback.ColRange(width == 3 ? 2 : 6, width))
            edge.SetTo(new Scalar(1, 2, 3, 255));
        using var frame = ScreenRecordingEncoder.PrepareCpuFrame(readback, 4, 2);
        Assert.IsTrue(readback.IsDisposed);
        Assert.IsTrue(frame.IsContinuous());
        Assert.AreEqual(new Size(4, 2), frame.Size());
        Assert.AreEqual(default(Vec4b), frame.At<Vec4b>(0, 0));
        Assert.AreEqual(new Vec4b(1, 2, 3, 255), frame.At<Vec4b>(1, 3));
        if (width == 3) Assert.AreEqual(frame.At<Vec4b>(1, 3), frame.At<Vec4b>(0, 2));
    }

    [TestMethod]
    public async Task WriteFrame_ChildDoesNotRead_InterruptsBlockingPipeWrite()
    {
        await using var process = Start("Start-Sleep -Seconds 15", TimeSpan.FromMilliseconds(500));
        var frame = new byte[4 * 1024 * 1024];
        var elapsed = Stopwatch.StartNew();
        Assert.ThrowsExactly<TimeoutException>(() => process.WriteFrame(frame));
        Assert.IsLessThan(TimeSpan.FromSeconds(10), elapsed.Elapsed);
    }

    [TestMethod]
    public async Task FinishAsync_ChildIgnoresEof_TimesOutAndReapsProcess()
    {
        await using var process = Start("Start-Sleep -Seconds 15", TimeSpan.FromMilliseconds(500));
        await Assert.ThrowsExactlyAsync<TimeoutException>(() => process.FinishAsync(CancellationToken.None));
    }

    [TestMethod]
    public async Task FinishAsync_CallerCancels_StopsChildAndPreservesCancellation()
    {
        await using var process = Start("Start-Sleep -Seconds 15", TimeSpan.FromSeconds(10));
        using var cancellation = new CancellationTokenSource();
        var finishing = process.FinishAsync(cancellation.Token);
        cancellation.Cancel();
        var error = await Assert.ThrowsAsync<OperationCanceledException>(() => finishing);
        Assert.AreEqual(cancellation.Token, error.CancellationToken);
    }

    [TestMethod]
    public async Task FinishAsync_ChildNeedsEof_DrainsCompleteFrameAndProgress()
    {
        await using var process = Start("""
            $buffer = New-Object System.IO.MemoryStream
            [Console]::OpenStandardInput().CopyTo($buffer)
            if ($buffer.Length -ne 65536) { exit 2 }
            [Console]::WriteLine('frame=    1')
            """, TimeSpan.FromSeconds(10));
        process.WriteFrame(new byte[65536]);
        await process.FinishAsync(CancellationToken.None);
        Assert.IsTrue(process.HasEncodedFrame);
    }

    [TestMethod]
    public async Task FinishAsync_ChildFails_ReportsStderrInsteadOfMissingFrame()
    {
        await using var process = Start("[Console]::Error.WriteLine('encoder failure'); exit 3", TimeSpan.FromSeconds(10));
        var error = await Assert.ThrowsExactlyAsync<InvalidDataException>(() => process.FinishAsync(CancellationToken.None));
        StringAssert.Contains(error.Message, "encoder failure");
        Assert.IsFalse(process.HasEncodedFrame);
    }

    private static RecordingFfmpegProcess Start(string script, TimeSpan timeout) => new(new ProcessStartInfo
    {
        FileName = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardInput = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        ArgumentList = { "-NoProfile", "-NonInteractive", "-Command", script }
    }, timeout);
}
#endif
