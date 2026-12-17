using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using KitopiaEx.CustomScenarioMethods;

namespace KitopiaTest.CustomScenario;

[TestClass]
public sealed class FileLifecycleNodeTests
{
    private readonly FileLifecycleNodes _nodes = new();
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("KitopiaLifecycle-");

    [TestCleanup]
    public void Cleanup() => _root.Delete(true);

    [TestMethod]
    public void DeletePermanently_RequiresExplicitConfirmationAndOnlyDeletesOneFile()
    {
        var file = Path.Combine(_root.FullName, "delete.txt");
        var other = Path.Combine(_root.FullName, "keep.txt");
        File.WriteAllText(file, "delete");
        File.WriteAllText(other, "keep");

        Assert.ThrowsExactly<InvalidOperationException>(() => _nodes.DeletePermanently(file));
        Assert.ThrowsExactly<FileNotFoundException>(() => _nodes.DeletePermanently(_root.FullName, true));
        Assert.ThrowsExactly<OperationCanceledException>(() => _nodes.DeletePermanently(file, true, new CancellationToken(true)));
        Assert.AreEqual("delete", File.ReadAllText(file));
        _nodes.DeletePermanently(file, confirm: true);
        Assert.IsFalse(File.Exists(file));
        Assert.ThrowsExactly<FileNotFoundException>(() => _nodes.DeletePermanently(file, true));
        Assert.AreEqual("keep", File.ReadAllText(other));
    }

    [TestMethod]
    public async Task TextNodes_CreateReplaceAndAppendUtf8WithoutBomOrExtraNewlines()
    {
        var file = Path.Combine(_root.FullName, "message.txt");
        Assert.AreEqual(file, await _nodes.AppendText(file, "original"));
        Assert.AreEqual("original", File.ReadAllText(file));
        Assert.AreEqual(file, await _nodes.OverwriteText(file, "你好"));
        Assert.AreEqual(file, await _nodes.AppendText(file, "\nKitopia"));
        CollectionAssert.AreEqual(Encoding.UTF8.GetBytes("你好\nKitopia"), File.ReadAllBytes(file));
        Assert.AreEqual("你好\nKitopia", await new FileNodes().ReadText(file));
    }

    [TestMethod]
    public async Task TextNodes_EncodingFails_PreserveOriginalAndRemovePartialFiles()
    {
        var file = Path.Combine(_root.FullName, "message.txt");
        await _nodes.OverwriteText(file, "original");
        var invalid = new string('A', 8192) + "\uD800";
        await Assert.ThrowsAsync<EncoderFallbackException>(() => _nodes.OverwriteText(file, invalid));
        await Assert.ThrowsAsync<EncoderFallbackException>(() => _nodes.AppendText(file, invalid));
        await Assert.ThrowsAsync<EncoderFallbackException>(() => _nodes.AppendText(Path.Combine(_root.FullName, "new"), invalid));
        Assert.AreEqual("original", File.ReadAllText(file));
        CollectionAssert.AreEqual(new[] { file }, Directory.GetFileSystemEntries(_root.FullName));
    }

    [TestMethod]
    public async Task FileDetails_ReturnByteCountUtcTimestampAndLowercaseDigest()
    {
        var file = Path.Combine(_root.FullName, "sample.txt");
        File.WriteAllText(file, "abc");
        Assert.AreEqual(3d, _nodes.FileSize(file));
        Assert.AreEqual(File.GetLastWriteTimeUtc(file).ToString("O", CultureInfo.InvariantCulture), _nodes.ModifiedTime(file));
        Assert.AreEqual("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", await _nodes.Sha256(file));
        File.Delete(file);
        Assert.ThrowsExactly<FileNotFoundException>(() => _nodes.ModifiedTime(file));
        Assert.ThrowsExactly<FileNotFoundException>(() => _nodes.FileSize(file));
        await Assert.ThrowsAsync<FileNotFoundException>(() => _nodes.Sha256(file));
    }

    [TestMethod]
    public async Task Zip_RoundTrip_PreservesOrderAndNeverOverwritesArchiveOrDestination()
    {
        var first = Path.Combine(_root.FullName, "说明.txt");
        var second = Path.Combine(_root.FullName, "data.bin");
        File.WriteAllText(first, "text");
        File.WriteAllBytes(second, [0, 255, 42]);
        var zip = Path.Combine(_root.FullName, "pack.zip");
        var folder = Path.Combine(_root.FullName, "unpacked");
        Assert.AreEqual(zip, await _nodes.CreateZip([second, first], zip));
        await Assert.ThrowsAsync<IOException>(() => _nodes.CreateZip([first], zip));
        var files = await _nodes.ExtractZip(zip, folder);
        CollectionAssert.AreEqual(new[] { Path.Combine(folder, "data.bin"), Path.Combine(folder, "说明.txt") }, files.ToArray());
        CollectionAssert.AreEqual(File.ReadAllBytes(second), File.ReadAllBytes(files[0]));
        Assert.AreEqual("text", File.ReadAllText(files[1]));
        File.WriteAllText(files[1], "keep");
        await Assert.ThrowsAsync<IOException>(() => _nodes.ExtractZip(zip, folder));
        Assert.AreEqual("keep", File.ReadAllText(files[1]));
    }

    [TestMethod]
    public async Task CreateZip_DuplicateNameOrMidBatchCancellation_RemovesTemporaryArchive()
    {
        var file = Path.Combine(_root.FullName, "one.txt");
        File.WriteAllText(file, "original");
        var zip = Path.Combine(_root.FullName, "pack.zip");
        await Assert.ThrowsAsync<InvalidDataException>(() => _nodes.CreateZip([file, file], zip));
        using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            _nodes.CreateZip(new CancelAfterFirst(file, cancellation), zip, cancellation.Token));
        CollectionAssert.AreEqual(new[] { file }, Directory.GetFileSystemEntries(_root.FullName));
        Assert.AreEqual("original", File.ReadAllText(file));
    }

    [TestMethod]
    public async Task LinkedDirectory_RejectsSourcesAndDestinationsWithoutFollowingLink()
    {
        var real = _root.CreateSubdirectory("real").FullName;
        var file = Path.Combine(real, "original.txt");
        var link = Path.Combine(_root.FullName, "link");
        File.WriteAllText(file, "keep");
        try
        {
            Directory.CreateSymbolicLink(link, real);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or PlatformNotSupportedException ||
                                   OperatingSystem.IsWindows() && ex is IOException)
        {
            Assert.Inconclusive(ex.Message);
        }
        var linkedFile = Path.Combine(link, "original.txt");
        var zip = Path.Combine(_root.FullName, "pack.zip");
        Assert.ThrowsExactly<IOException>(() => _nodes.DeletePermanently(linkedFile, true));
        await Assert.ThrowsAsync<IOException>(() => _nodes.CreateZip([linkedFile], zip));
        await _nodes.CreateZip([file], zip);
        await Assert.ThrowsAsync<IOException>(() => _nodes.ExtractZip(zip, Path.Combine(link, "new")));
        CollectionAssert.AreEqual(new[] { file }, Directory.GetFileSystemEntries(real));
        Assert.AreEqual("keep", File.ReadAllText(file));
    }

    [TestMethod]
    public async Task ExtractZip_NestedDirectories_ReturnsOnlyFilesAndPreservesEmptyFolders()
    {
        var zip = Path.Combine(_root.FullName, "nested.zip");
        var target = Path.Combine(_root.FullName, "new");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            archive.CreateEntry("empty/");
            using var writer = new StreamWriter(archive.CreateEntry("nested/child.txt").Open());
            writer.Write("text");
        }
        var files = await _nodes.ExtractZip(zip, target);
        Assert.IsTrue(Directory.Exists(Path.Combine(target, "empty")));
        CollectionAssert.AreEqual(new[] { Path.Combine(target, "nested", "child.txt") }, files.ToArray());
        Assert.AreEqual("text", File.ReadAllText(files[0]));
    }

    [TestMethod]
    [DataRow("../escape", 0)]
    [DataRow("..\\escape", 0)]
    [DataRow("nested/../../escape", 0)]
    [DataRow("/absolute", 0)]
    [DataRow("C:/absolute", 0)]
    [DataRow("file:stream", 0)]
    [DataRow("NUL.txt", 0)]
    [DataRow("link", 0xA000)]
    [DataRow("junction/", 0x400)]
    public async Task ExtractZip_UnsafeEntryAfterValidFile_RejectsAndRemovesStaging(string name, int attributes)
    {
        var zip = Path.Combine(_root.FullName, "unsafe.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            archive.CreateEntry("ok.txt");
            archive.CreateEntry(name).ExternalAttributes = attributes == 0xA000 ? attributes << 16 : attributes;
        }
        await Assert.ThrowsAsync<InvalidDataException>(() => _nodes.ExtractZip(zip, Path.Combine(_root.FullName, "new")));
        CollectionAssert.AreEqual(new[] { zip }, Directory.GetFileSystemEntries(_root.FullName));
    }

    [TestMethod]
    public async Task ExtractZip_EntryCountLimit_RejectsBeforePublishing()
    {
        var zip = Path.Combine(_root.FullName, "many.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
            for (var i = 0; i < 4097; i++) archive.CreateEntry(i.ToString(CultureInfo.InvariantCulture));
        await Assert.ThrowsAsync<InvalidDataException>(() => _nodes.ExtractZip(zip, Path.Combine(_root.FullName, "new")));
        CollectionAssert.AreEqual(new[] { zip }, Directory.GetFileSystemEntries(_root.FullName));
    }

    [TestMethod]
    [DataRow(512 * 1024 * 1024 + 1)]
    [DataRow(1)]
    public async Task ExtractZip_OversizedOrTruncatedEntry_RejectsWithoutLargeFixture(int declaredLength)
    {
        var zip = Path.Combine(_root.FullName, "invalid.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create)) archive.CreateEntry("empty");
        var bytes = File.ReadAllBytes(zip);
        // Change only the uncompressed size in the single central directory entry.
        var header = bytes.AsSpan().IndexOf("PK\u0001\u0002"u8);
        Assert.IsTrue(header >= 0);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(header + 24), declaredLength);
        File.WriteAllBytes(zip, bytes);
        await Assert.ThrowsAsync<InvalidDataException>(() => _nodes.ExtractZip(zip, Path.Combine(_root.FullName, "new")));
        CollectionAssert.AreEqual(new[] { zip }, Directory.GetFileSystemEntries(_root.FullName));
    }

    [TestMethod]
    public async Task CancelledBeforeStart_DoesNotChangeFilesOrCreateOutputs()
    {
        var file = Path.Combine(_root.FullName, "original");
        File.WriteAllText(file, "keep");
        var ct = new CancellationToken(true);
        await Assert.ThrowsAsync<OperationCanceledException>(() => _nodes.OverwriteText(file, "new", ct));
        await Assert.ThrowsAsync<OperationCanceledException>(() => _nodes.AppendText(file, "new", ct));
        await Assert.ThrowsAsync<OperationCanceledException>(() => _nodes.Sha256(file, ct));
        await Assert.ThrowsAsync<OperationCanceledException>(() => _nodes.ExtractZip(file, Path.Combine(_root.FullName, "new"), ct));
        Assert.AreEqual("keep", File.ReadAllText(file));
        CollectionAssert.AreEqual(new[] { file }, Directory.GetFileSystemEntries(_root.FullName));
    }

    private sealed class CancelAfterFirst(string file, CancellationTokenSource cancellation) : IReadOnlyList<string>
    {
        public int Count => 2;
        public string this[int index] => file;

        public IEnumerator<string> GetEnumerator()
        {
            yield return file;
            cancellation.Cancel();
            yield return file;
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
