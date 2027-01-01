using Kitopia.Mobile.Services;

namespace KitopiaTest.Mobile;

[TestClass]
public sealed class MobileChatPlatformServiceTests
{
    [TestMethod]
    public void GetDisplayContext_WhenTopLevelIsUnavailable_ReturnsInactiveContext()
    {
        var topLevel = new MobileTopLevelContext();
        var service = new MobileChatPlatformService(topLevel);

        var context = service.GetDisplayContext(selectedConversationId: "peer-1");

        Assert.IsFalse(context.IsMainWindowActive);
        Assert.IsFalse(context.IsChatPageOpen);
    }

    [TestMethod]
    public void MobileFileCache_CreatePath_PreservesSafeNameAndAvoidsCollisions()
    {
        var cacheRoot = Path.Combine(Path.GetTempPath(), $"kitopia-mobile-cache-{Guid.NewGuid():N}");
        try
        {
            var first = MobileFileCache.CreatePath(cacheRoot, "report final.pdf");
            var second = MobileFileCache.CreatePath(cacheRoot, "report final.pdf");

            Assert.AreEqual("report final.pdf", Path.GetFileName(first));
            Assert.AreEqual("report final.pdf", Path.GetFileName(second));
            Assert.AreNotEqual(Path.GetDirectoryName(first), Path.GetDirectoryName(second));
        }
        finally
        {
            if (Directory.Exists(cacheRoot))
            {
                Directory.Delete(cacheRoot, recursive: true);
            }
        }
    }

    [TestMethod]
    public async Task CopyAsync_ValidSource_WritesBytesAndClosesStreams()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            byte[] bytes = [1, 2, 3];
            var source = new MemoryStream(bytes);
            var path = await MobileFileCache.CopyAsync("../unsafe?.bin", () => Task.FromResult<Stream>(source), root.FullName);

            Assert.IsFalse(source.CanRead);
            Assert.AreEqual("unsafe_.bin", Path.GetFileName(path));
            CollectionAssert.AreEqual(bytes, await File.ReadAllBytesAsync(path));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CopyAsync_PartialWriteFailsOrIsCancelled_RemovesOnlyThisCopy(bool cancel)
    {
        var root = Directory.CreateTempSubdirectory();
        using var cancellation = new CancellationTokenSource();
        try
        {
            var existing = root.CreateSubdirectory("existing");
            var source = new InterruptedStream(cancel ? cancellation : null);
            Task Copy() => MobileFileCache.CopyAsync("file.bin", () => Task.FromResult<Stream>(source),
                root.FullName, cancellation.Token);

            if (cancel)
                await Assert.ThrowsAsync<OperationCanceledException>(Copy);
            else
                await Assert.ThrowsExactlyAsync<IOException>(Copy);

            Assert.IsFalse(source.CanRead);
            Assert.AreEqual(existing.FullName, root.GetFileSystemInfos().Single().FullName);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [TestMethod]
    public void MobileFileCache_SanitizeFileName_RemovesTraversalAndInvalidCharacters()
    {
        var sanitized = MobileFileCache.SanitizeFileName(@"..\unsafe?.txt");

        Assert.AreEqual("unsafe_.txt", sanitized);
        Assert.AreEqual("file", MobileFileCache.SanitizeFileName(".."));
    }

    private sealed class InterruptedStream(CancellationTokenSource? cancellation) : MemoryStream
    {
        public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
        {
            await destination.WriteAsync(new byte[] { 1 }, cancellationToken);
            cancellation?.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            throw new IOException("Source disconnected");
        }
    }
}
