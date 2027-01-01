using System.Buffers;
using System.IO.Pipelines;

namespace Kitopia.Feature.DeviceCommunication.Transport;

public static class LocalDataPipeIo
{
    public static async Task<byte[]?> ReadExactlyOrEndAsync(
        PipeReader payloadReader,
        int byteCount,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(byteCount);
        var buffer = new byte[byteCount];
        var filled = await ReadIntoAsync(payloadReader, buffer, cancellationToken);
        if (filled == byteCount) return buffer;
        if (filled == 0) return null;
        throw new EndOfStreamException("Unexpected end of stream while reading fixed-length data.");
    }

    public static async Task<byte[]> ReadExactlyAsync(
        PipeReader payloadReader,
        int byteCount,
        CancellationToken cancellationToken) =>
        await ReadExactlyOrEndAsync(payloadReader, byteCount, cancellationToken)
        ?? throw new EndOfStreamException("Unexpected end of stream.");

    public static async Task<byte[]> ReadUpToAsync(
        PipeReader payloadReader,
        int maxByteCount,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxByteCount);
        var buffer = new byte[maxByteCount];
        var filled = await ReadIntoAsync(payloadReader, buffer, cancellationToken);
        return filled == buffer.Length ? buffer : buffer[..filled];
    }

    private static async Task<int> ReadIntoAsync(PipeReader reader, byte[] buffer, CancellationToken token)
    {
        var filled = 0;
        while (filled < buffer.Length)
        {
            var read = await reader.ReadAsync(token);
            var part = read.Buffer.Slice(0, Math.Min(read.Buffer.Length, buffer.Length - filled));
            part.CopyTo(buffer.AsSpan(filled));
            filled += (int)part.Length;
            // Leave the next buffered field unexamined so the next read never waits for another write.
            reader.AdvanceTo(part.End);
            if (read.IsCompleted) break;
        }
        return filled;
    }

    public static async Task CopyExactlyToStreamAsync(
        PipeReader payloadReader,
        Stream stream,
        int byteCount,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(byteCount);
        var remaining = byteCount;
        while (remaining > 0)
        {
            var read = await payloadReader.ReadAsync(cancellationToken);
            var part = read.Buffer.Slice(0, Math.Min(read.Buffer.Length, remaining));
            if (stream != Stream.Null)
            {
                foreach (var segment in part)
                    await stream.WriteAsync(segment, cancellationToken);
            }
            remaining -= (int)part.Length;
            payloadReader.AdvanceTo(part.End);
            if (read.IsCompleted && remaining > 0)
                throw new EndOfStreamException("Unexpected end of stream while reading frame payload.");
        }
    }

    public static Task DrainExactlyAsync(
        PipeReader payloadReader,
        int byteCount,
        CancellationToken cancellationToken) =>
        CopyExactlyToStreamAsync(payloadReader, Stream.Null, byteCount, cancellationToken);
}
