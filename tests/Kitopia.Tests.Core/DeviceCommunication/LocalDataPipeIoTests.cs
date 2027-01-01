using System.IO.Pipelines;
using Kitopia.Feature.DeviceCommunication.Transport;

namespace KitopiaTest.DeviceCommunication;

[TestClass]
public sealed class LocalDataPipeIoTests
{
    [TestMethod]
    public async Task BufferedFields_CanBeConsumedWithoutWaitingForAnotherWrite()
    {
        var pipe = new Pipe();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = timeout.Token;
        using var output = new MemoryStream();
        await pipe.Writer.WriteAsync(new byte[] { 1, 2, 3, 4, 5 }, token);
        try
        {
            CollectionAssert.AreEqual(new byte[] { 1 }, await LocalDataPipeIo.ReadUpToAsync(pipe.Reader, 1, token));
            await LocalDataPipeIo.CopyExactlyToStreamAsync(pipe.Reader, output, 2, token);
            CollectionAssert.AreEqual(new byte[] { 2, 3 }, output.ToArray());
            await LocalDataPipeIo.DrainExactlyAsync(pipe.Reader, 1, token);
            CollectionAssert.AreEqual(new byte[] { 5 }, await LocalDataPipeIo.ReadExactlyAsync(pipe.Reader, 1, token));
        }
        finally
        {
            await pipe.Writer.CompleteAsync();
            await pipe.Reader.CompleteAsync();
        }
    }

    [TestMethod]
    public async Task EndOfStream_PreservesShortReadAndExactReadContracts()
    {
        var pipe = new Pipe();
        await pipe.Writer.WriteAsync(new byte[] { 1, 2 });
        await pipe.Writer.CompleteAsync();
        CollectionAssert.AreEqual(new byte[] { 1, 2 }, await LocalDataPipeIo.ReadUpToAsync(pipe.Reader, 4, default));
        Assert.IsNull(await LocalDataPipeIo.ReadExactlyOrEndAsync(pipe.Reader, 1, default));
        Assert.IsEmpty((await LocalDataPipeIo.ReadExactlyOrEndAsync(pipe.Reader, 0, default))!);
        await Assert.ThrowsExactlyAsync<EndOfStreamException>(() => LocalDataPipeIo.DrainExactlyAsync(pipe.Reader, 1, default));
        await pipe.Reader.CompleteAsync();
    }
}
