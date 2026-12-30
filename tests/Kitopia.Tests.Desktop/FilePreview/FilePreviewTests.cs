using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Kitopia.Desktop.Features.Search.Preview;
using Kitopia.Desktop.Features.Search.ViewModels;
using Kitopia.Feature.Localization;
using OpenCvSharp;

namespace KitopiaTest;

[TestClass]
public sealed class FilePreviewTests
{
    private string _directory = null!;

    [TestInitialize]
    public void Initialize() => _directory = Directory.CreateTempSubdirectory("Kitopia-file-preview-").FullName;

    [TestCleanup]
    public void Cleanup() => Directory.Delete(_directory, recursive: true);

    [TestMethod]
    [DataRow(".txt")]
    [DataRow(".md")]
    [DataRow(".cs")]
    [DataRow(".html")]
    public async Task LoadAsync_TextFile_PreviewsFileContentsWithoutExecutingMarkup(string extension)
    {
        var path = Path.Combine(_directory, "预览" + extension);
        const string text = "文件内容\n<script>alert('test')</script>";
        await File.WriteAllTextAsync(path, text, Encoding.UTF8);
        var preview = await FilePreviewLoader.LoadAsync(path);
        Assert.AreEqual(text, preview.Text);
        Assert.IsNull(preview.NativePath);
        Assert.AreEqual(Path.GetFileName(path), preview.Name);
    }

    [TestMethod]
    public async Task LoadAsync_LargeText_LimitsPreviewAndReportsTruncation()
    {
        var path = Path.Combine(_directory, "large.log");
        await File.WriteAllTextAsync(path, new string('x', 300_000));
        var preview = await FilePreviewLoader.LoadAsync(path);
        Assert.AreEqual(256 * 1024, preview.Text!.Length);
        Assert.IsNotNull(preview.Notice);
    }

    [TestMethod]
    public async Task LoadAsync_UnicodeText_DetectsByteOrderMark()
    {
        var path = Path.Combine(_directory, "unicode.txt");
        await File.WriteAllTextAsync(path, "你好，文件速览", Encoding.Unicode);
        Assert.AreEqual("你好，文件速览", (await FilePreviewLoader.LoadAsync(path)).Text);
    }

    [TestMethod]
    public async Task LoadAsync_Zip_ListsEntriesWithoutExtractingPaths()
    {
        var path = Path.Combine(_directory, "archive.zip");
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            archive.CreateEntry("folder/");
            using var writer = new StreamWriter(archive.CreateEntry("../../outside.txt").Open());
            writer.Write("preview only");
        }
        var preview = await FilePreviewLoader.LoadAsync(path);
        Assert.AreEqual(2, preview.Entries!.Count);
        Assert.IsTrue(preview.Entries[0].IsDirectory);
        Assert.AreEqual("../../outside.txt", preview.Entries[1].Name);
        CollectionAssert.AreEqual(new[] { path }, Directory.GetFiles(_directory));
    }

    [TestMethod]
    public async Task LoadAsync_LargeZip_CountsAllChildrenAndPrioritizesLateDirectories()
    {
        var path = Path.Combine(_directory, "large.zip");
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            for (var i = 0; i < 550; i++) archive.CreateEntry($"parent/{i}.txt");
            archive.CreateEntry("parent/late/a.txt");
            archive.CreateEntry("parent/late/b.txt");
            archive.CreateEntry("parent/another/");
            archive.CreateEntry("sibling.txt");
        }

        var preview = await FilePreviewLoader.LoadAsync(path, "parent");
        Assert.AreEqual(Lang.Format("lang.kitopia.messages.value_items_showing_the_first_500", 552), preview.Notice);
        Assert.IsNotNull(preview.Entries);
        Assert.AreEqual(500, preview.Entries.Count);
        Assert.AreEqual("parent/late", preview.Entries[0].ArchiveEntryPath);
        Assert.AreEqual("parent/another", preview.Entries[1].ArchiveEntryPath);
        Assert.AreEqual("parent/497.txt", preview.Entries[^1].ArchiveEntryPath);
        var hiddenFile = await FilePreviewLoader.LoadAsync(path, "parent/549.txt");
        Assert.IsTrue(hiddenFile.RequiresArchiveExtraction);
    }

    [TestMethod]
    public async Task LoadAsync_Directory_ListsFilesAndFolders()
    {
        Directory.CreateDirectory(Path.Combine(_directory, "folder"));
        await File.WriteAllTextAsync(Path.Combine(_directory, "file.txt"), "hello");
        var preview = await FilePreviewLoader.LoadAsync(_directory);
        Assert.AreEqual(2, preview.Entries!.Count);
        Assert.IsTrue(preview.Entries.Any(entry => entry.Name == "folder" && entry.IsDirectory));
        Assert.IsTrue(preview.Entries.Any(entry => entry.Name == "file.txt" && !entry.IsDirectory));
    }

    [TestMethod]
    [DataRow(".pdf")]
    [DataRow(".mp4")]
    [DataRow(".wav")]
    [DataRow(".docx")]
    public async Task LoadAsync_NativeFormat_RoutesToFilePreviewHost(string extension)
    {
        var path = Path.Combine(_directory, "file" + extension);
        await File.WriteAllBytesAsync(path, [1, 2, 3]);
        var preview = await FilePreviewLoader.LoadAsync(path);
        Assert.AreEqual(path, preview.NativePath);
        Assert.IsNull(preview.Text);
    }

    [TestMethod]
    public async Task LoadAsync_AnimatedWebp_KeepsNativePlayback()
    {
        var path = Path.Combine(_directory, "animated.webp");
        await File.WriteAllBytesAsync(path, CreateAnimatedWebp());

        var preview = await FilePreviewLoader.LoadAsync(path);
        Assert.AreEqual(path, preview.NativePath);
        Assert.IsNull(preview.Image);
    }

    private static byte[] CreateAnimatedWebp()
    {
        static byte[] EncodeFrameChunk(Scalar bgr)
        {
            using var mat = new Mat(16, 16, MatType.CV_8UC3, bgr);
            Cv2.ImEncode(".webp", mat, out var webp, [new ImageEncodingParam(ImwriteFlags.WebPQuality, 100)]);
            // Extract inner VP8/VP8L chunk from the single-frame RIFF/WEBP container.
            var chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(webp.AsSpan(16, 4));
            var paddedLength = (int)(chunkSize + (chunkSize & 1));
            return webp.AsSpan(12, 8 + paddedLength).ToArray();
        }

        static void WriteChunk(Stream output, ReadOnlySpan<byte> fourCc, ReadOnlySpan<byte> payload)
        {
            Span<byte> sizeBytes = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(sizeBytes, (uint)payload.Length);
            output.Write(fourCc);
            output.Write(sizeBytes);
            output.Write(payload);
            if ((payload.Length & 1) != 0) output.WriteByte(0);
        }

        static byte[] BuildFramePayload(byte[] imageChunk)
        {
            var payload = new byte[16 + imageChunk.Length];
            // 16x16 canvas at (0,0), stored as dimension minus 1; duration 100 ms.
            payload[6] = 15;
            payload[9] = 15;
            payload[12] = 100;
            payload[15] = 0x02; // do not blend
            imageChunk.CopyTo(payload.AsSpan(16));
            return payload;
        }

        using var body = new MemoryStream();
        body.Write("WEBP"u8);

        Span<byte> vp8x = stackalloc byte[10];
        vp8x[0] = 0x02; // animation flag
        vp8x[4] = 15;   // width - 1
        vp8x[7] = 15;   // height - 1
        WriteChunk(body, "VP8X"u8, vp8x);

        Span<byte> anim = stackalloc byte[6];
        WriteChunk(body, "ANIM"u8, anim);
        WriteChunk(body, "ANMF"u8, BuildFramePayload(EncodeFrameChunk(new Scalar(88, 139, 34))));
        WriteChunk(body, "ANMF"u8, BuildFramePayload(EncodeFrameChunk(new Scalar(0, 0, 255))));

        using var riff = new MemoryStream();
        Span<byte> riffSize = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(riffSize, (uint)body.Length);
        riff.Write("RIFF"u8);
        riff.Write(riffSize);
        body.Position = 0;
        body.CopyTo(riff);
        return riff.ToArray();
    }

    [TestMethod]
    public async Task SetFilesAsync_MultipleFiles_NavigatesAndStopsAtBoundaries()
    {
        var first = Path.Combine(_directory, "first.txt");
        var second = Path.Combine(_directory, "second.txt");
        await File.WriteAllTextAsync(first, "first");
        await File.WriteAllTextAsync(second, "second");
        using var model = new MouseQuickWindowViewModel();
        await model.SetFilesAsync([first, second]);
        Assert.AreEqual("first", model.PreviewText);
        Assert.IsFalse(model.PreviousCommand.CanExecute(null));
        Assert.IsTrue(model.NextCommand.CanExecute(null));
        await model.NextCommand.ExecuteAsync(null);
        Assert.AreEqual("second", model.PreviewText);
        Assert.AreEqual("2 / 2", model.PositionLabel);
        Assert.IsFalse(model.NextCommand.CanExecute(null));
        await model.PreviousCommand.ExecuteAsync(null);
        Assert.AreEqual(first, model.SelectedPath);
    }

    [TestMethod]
    public async Task SetFilesAsync_SelectionChangesDuringLoad_KeepsLatestFile()
    {
        var first = Path.Combine(_directory, "first.txt");
        var second = Path.Combine(_directory, "second.txt");
        await File.WriteAllTextAsync(first, new string('a', 300_000));
        await File.WriteAllTextAsync(second, "latest");
        using var model = new MouseQuickWindowViewModel();
        var firstLoad = model.SetFilesAsync([first]);
        await model.SetFilesAsync([second]);
        await firstLoad;
        Assert.AreEqual(second, model.SelectedPath);
        Assert.AreEqual("latest", model.PreviewText);
        Assert.IsFalse(model.IsLoading);
    }

    [TestMethod]
    [DataRow(".png")]
    [DataRow(".webp")]
    public async Task SetFilesAsync_CorruptedImage_ShowsErrorWithoutThrowing(string extension)
    {
        var path = Path.Combine(_directory, "broken" + extension);
        await File.WriteAllBytesAsync(path, [0, 1, 2]);
        using var model = new MouseQuickWindowViewModel();
        await model.SetFilesAsync([path]);
        Assert.IsNotNull(model.Message);
        Assert.IsFalse(model.IsLoading);
        Assert.IsNull(model.PreviewImage);
    }

    [TestMethod]
    public async Task SetFilesAsync_CorruptedArchive_ShowsErrorAndRecovers()
    {
        var archive = Path.Combine(_directory, "broken.zip");
        var text = Path.Combine(_directory, "valid.txt");
        await File.WriteAllBytesAsync(archive, [0, 1, 2]);
        await File.WriteAllTextAsync(text, "valid content");
        using var model = new MouseQuickWindowViewModel();
        await model.SetFilesAsync([archive]);
        Assert.IsNotNull(model.Message);
        Assert.IsFalse(model.IsLoading);
        await model.SetFilesAsync([text]);
        Assert.IsNull(model.Message);
        Assert.AreEqual("valid content", model.PreviewText);
    }

    [TestMethod]
    public async Task SetFilesAsync_MissingFile_ShowsErrorAndCanLoadAnotherSelection()
    {
        using var model = new MouseQuickWindowViewModel();
        await model.SetFilesAsync([Path.Combine(_directory, "missing.png")]);
        Assert.IsNotNull(model.Message);
        Assert.IsFalse(model.IsLoading);
        await model.SetFilesAsync([]);
        Assert.IsFalse(model.OpenFileCommand.CanExecute(null));
        Assert.IsFalse(model.NextCommand.CanExecute(null));
    }

    [TestMethod]
    public async Task LoadAsync_ZipWithGb18030EntryNames_DecodesChineseAndNavigatesHierarchy()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var gb18030 = Encoding.GetEncoding("GB18030");
        var path = Path.Combine(_directory, "B站【大鱼DIY】3D打印机_朱雀V1.04全套资料.zip");
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Create, gb18030))
        {
            archive.CreateEntry("B站【大鱼DIY】3D打印机_朱雀V1.04全套资料/");
            archive.CreateEntry("B站【大鱼DIY】3D打印机_朱雀V1.04全套资料/打印件/");
            using (var writer = new StreamWriter(
                       archive.CreateEntry("B站【大鱼DIY】3D打印机_朱雀V1.04全套资料/打印件/说明.txt").Open(),
                       gb18030))
            {
                writer.Write("朱雀V1.04组装说明");
            }
            using (var writer2 = new StreamWriter(
                       archive.CreateEntry("B站【大鱼DIY】3D打印机_朱雀V1.04全套资料/打印件/补充.txt").Open(),
                       gb18030))
            {
                writer2.Write("补充说明内容");
            }
        }

        using var model = new MouseQuickWindowViewModel();
        await model.SetFilesAsync([path]);
        Assert.IsTrue(model.ShowNavigationBar);
        Assert.IsNotNull(model.Entries);
        Assert.AreEqual(1, model.Entries.Count);
        Assert.AreEqual("B站【大鱼DIY】3D打印机_朱雀V1.04全套资料", model.Entries[0].Name);
        Assert.IsTrue(model.Entries[0].IsDirectory);

        await model.OpenEntryCommand.ExecuteAsync(model.Entries[0]);
        Assert.IsNotNull(model.Entries);
        Assert.AreEqual(1, model.Entries.Count);
        Assert.AreEqual("打印件", model.Entries[0].Name);
        Assert.IsTrue(model.Entries[0].IsDirectory);
        Assert.IsTrue(model.CanNavigateUp);

        await model.OpenEntryCommand.ExecuteAsync(model.Entries[0]);
        Assert.IsNotNull(model.Entries);
        Assert.AreEqual(2, model.Entries.Count);
        var firstFile = model.Entries.Single(e => e.Name == "说明.txt");
        Assert.IsFalse(firstFile.IsDirectory);

        await model.OpenEntryCommand.ExecuteAsync(firstFile);
        Assert.IsTrue(model.IsArchiveExtractPromptVisible);
        Assert.IsFalse(model.ShowOpenFileButton);
        Assert.IsNull(model.PreviewText);
        Assert.AreEqual(path, model.SelectedPath);

        await model.CancelArchiveExtractCommand.ExecuteAsync(null);
        Assert.IsFalse(model.IsArchiveExtractPromptVisible);
        Assert.IsNotNull(model.Entries);
        Assert.AreEqual(2, model.Entries.Count);

        await model.OpenEntryCommand.ExecuteAsync(model.Entries.Single(e => e.Name == "说明.txt"));
        Assert.IsTrue(model.IsArchiveExtractPromptVisible);
        model.DontAskArchiveExtractAgain = true;
        await model.ConfirmArchiveExtractCommand.ExecuteAsync(null);
        Assert.IsFalse(model.IsArchiveExtractPromptVisible);
        Assert.AreEqual("朱雀V1.04组装说明", model.PreviewText);
        Assert.AreNotEqual(path, model.SelectedPath);
        Assert.IsTrue(File.Exists(model.SelectedPath));
        Assert.IsTrue(model.ShowNavigationBar);
        Assert.IsTrue(model.CanNavigateUp);

        await model.NavigateUpCommand.ExecuteAsync(null);
        Assert.IsNotNull(model.Entries);
        var secondFile = model.Entries.Single(e => e.Name == "补充.txt");

        await model.OpenEntryCommand.ExecuteAsync(secondFile);
        Assert.IsFalse(model.IsArchiveExtractPromptVisible);
        Assert.AreEqual("补充说明内容", model.PreviewText);

        await model.NavigateUpCommand.ExecuteAsync(null);
        await model.NavigateUpCommand.ExecuteAsync(null);
        Assert.IsNotNull(model.Entries);
        Assert.AreEqual("打印件", model.Entries[0].Name);

        await model.NavigateUpCommand.ExecuteAsync(null);
        Assert.IsNotNull(model.Entries);
        Assert.AreEqual("B站【大鱼DIY】3D打印机_朱雀V1.04全套资料", model.Entries[0].Name);
        Assert.AreEqual(path, model.SelectedPath);
        Assert.IsFalse(model.CanNavigateUp);
        Assert.IsFalse(model.NavigateUpCommand.CanExecute(null));
    }

    [TestMethod]
    public async Task SetFilesAsync_Directory_NavigatesSubfoldersFilesAndParent()
    {
        var subFolder = Path.Combine(_directory, "子文件夹");
        var nestedFile = Path.Combine(subFolder, "readme.txt");
        Directory.CreateDirectory(subFolder);
        await File.WriteAllTextAsync(nestedFile, "子目录文件内容", Encoding.UTF8);

        using var model = new MouseQuickWindowViewModel();
        await model.SetFilesAsync([_directory]);
        Assert.IsTrue(model.ShowNavigationBar);
        Assert.IsFalse(model.CanNavigateUp);
        Assert.IsFalse(model.NavigateUpCommand.CanExecute(null));
        Assert.IsNotNull(model.Entries);
        var folderEntry = model.Entries.Single(entry => entry.Name == "子文件夹");
        Assert.IsTrue(folderEntry.IsDirectory);

        await model.OpenEntryCommand.ExecuteAsync(folderEntry);
        Assert.AreEqual(subFolder, model.SelectedPath);
        Assert.IsTrue(model.CanNavigateUp);
        Assert.IsNotNull(model.Entries);
        var fileEntry = model.Entries.Single(entry => entry.Name == "readme.txt");
        Assert.IsFalse(fileEntry.IsDirectory);

        await model.OpenEntryCommand.ExecuteAsync(fileEntry);
        Assert.AreEqual(nestedFile, model.SelectedPath);
        Assert.AreEqual("子目录文件内容", model.PreviewText);
        Assert.IsTrue(model.ShowNavigationBar);
        Assert.IsTrue(model.CanNavigateUp);

        await model.NavigateUpCommand.ExecuteAsync(null);
        Assert.AreEqual(subFolder, model.SelectedPath);
        Assert.IsTrue(model.CanNavigateUp);
        Assert.IsNotNull(model.Entries);

        await model.NavigateUpCommand.ExecuteAsync(null);
        Assert.AreEqual(_directory, model.SelectedPath);
        Assert.IsFalse(model.CanNavigateUp);
        Assert.IsFalse(model.NavigateUpCommand.CanExecute(null));
        Assert.IsNotNull(model.Entries);
    }
}
