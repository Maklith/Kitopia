using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;

namespace Kitopia.Desktop.Platform.Windows.ScreenCapture;

internal sealed class RecordingFfmpegProcess : IAsyncDisposable
{
    private readonly Process _process;
    private readonly Stream? _input;
    private readonly Queue<string> _errors = new();
    private readonly CancellationTokenSource _deadline = new();
    private readonly CancellationTokenRegistration _abort;
    private readonly TimeSpan _timeout;
    private volatile bool _hasEncodedFrame;

    public bool HasEncodedFrame => _hasEncodedFrame;

    public RecordingFfmpegProcess(ProcessStartInfo start, TimeSpan timeout)
    {
        _timeout = timeout;
        _process = new Process { StartInfo = start };
        _process.ErrorDataReceived += (_, args) =>
        {
            if (args.Data is not { } line) return;
            if (_errors.Count == 32) _errors.Dequeue();
            _errors.Enqueue(line);
        };
        if (start.RedirectStandardOutput)
            _process.OutputDataReceived += (_, args) =>
            {
                if (args.Data is { } line && line.StartsWith("frame=", StringComparison.Ordinal) &&
                    int.TryParse(line.AsSpan("frame=".Length), NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out var frames) && frames > 0)
                    _hasEncodedFrame = true;
            };

        try
        {
            if (!_process.Start()) throw new InvalidOperationException("Unable to start FFmpeg.");
            _abort = _deadline.Token.Register(Kill);
            if (start.RedirectStandardInput) _input = _process.StandardInput.BaseStream;
            _process.BeginErrorReadLine();
            if (start.RedirectStandardOutput) _process.BeginOutputReadLine();
        }
        catch
        {
            _deadline.Cancel();
            _abort.Dispose();
            _deadline.Dispose();
            _input?.Dispose();
            _process.Dispose();
            throw;
        }
    }

    public void WriteFrame(ReadOnlySpan<byte> frame)
    {
        // Redirected stdin is synchronous on Windows. Killing the reader unblocks Write without
        // letting a detached writer outlive the Mat, or truncating a frame on ordinary Stop.
        _deadline.CancelAfter(_timeout);
        try
        {
            _input!.Write(frame);
        }
        catch (IOException exception) when (_deadline.IsCancellationRequested)
        {
            throw new TimeoutException("FFmpeg stopped reading video frames.", exception);
        }
        finally
        {
            _deadline.CancelAfter(Timeout.InfiniteTimeSpan);
        }
        if (_deadline.IsCancellationRequested) throw new TimeoutException("FFmpeg stopped reading video frames.");
    }

    public async Task FinishAsync(CancellationToken cancellationToken)
    {
        _deadline.CancelAfter(_timeout);
        using var registration = cancellationToken.Register(_deadline.Cancel);
        try
        {
            _input?.Dispose();
            // WaitForExitAsync also joins both Begin*ReadLine readers before we inspect their results.
            await _process.WaitForExitAsync(_deadline.Token).ConfigureAwait(false);
            _deadline.Token.ThrowIfCancellationRequested();
            if (_process.ExitCode != 0)
                throw new InvalidDataException($"FFmpeg failed ({_process.ExitCode}): {string.Join(Environment.NewLine, _errors)}");
        }
        catch (OperationCanceledException exception) when (_deadline.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException("FFmpeg did not finish in time.", exception);
        }
        finally
        {
            _deadline.CancelAfter(Timeout.InfiniteTimeSpan);
        }
    }

    private void Kill()
    {
        try { _process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        catch (Exception exception) when (exception is Win32Exception or AggregateException)
        {
            try { _process.Kill(); }
            catch (InvalidOperationException) { }
            catch (Win32Exception error) { Debug.WriteLine(error); }
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _abort.DisposeAsync().ConfigureAwait(false);
            if (!_process.HasExited) Kill();
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await _process.WaitForExitAsync(cleanup.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception)
        {
            throw new TimeoutException("FFmpeg did not terminate after being stopped.", exception);
        }
        finally
        {
            _deadline.Dispose();
            _input?.Dispose();
            _process.Dispose();
        }
    }
}
