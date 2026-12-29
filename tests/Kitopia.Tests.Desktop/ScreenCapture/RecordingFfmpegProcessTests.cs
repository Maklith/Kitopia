#if WINDOWS
using System.Diagnostics;
using Kitopia.Desktop.Platform.Windows.ScreenCapture;

namespace KitopiaTest;

[TestClass]
public sealed class RecordingFfmpegProcessTests
{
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
