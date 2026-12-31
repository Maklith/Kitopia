using System.IO.Compression;
using System.Text;
using Kitopia.Desktop.Features.Search.Semantic;
using Kitopia.Desktop.Features.Services.Config;
using PluginCore.Config;

namespace KitopiaTest.Search;

[TestClass]
[DoNotParallelize]
public sealed class DocumentTextExtractorTests
{
    private Dictionary<string, ConfigBase>? _originalConfigs;

    [TestInitialize]
    public void Initialize()
    {
        _originalConfigs = ConfigManger.Configs;
        ConfigManger.Configs = new Dictionary<string, ConfigBase>
        {
            ["KitopiaConfig"] = new KitopiaConfig { Name = "KitopiaConfig" }
        };
    }

    [TestCleanup]
    public void Cleanup()
    {
        ConfigManger.Configs = _originalConfigs!;
    }

    [TestMethod]
    public async Task ExtractChunksAsync_TextFile_StreamsAllTextInChunks()
    {
        var path = CreateTemporaryPath(".txt");
        try
        {
            await File.WriteAllTextAsync(path, string.Concat(Enumerable.Repeat("Termius connection profile ", 80)));
            Assert.IsFalse(DocumentTextExtractor.TryCreateSource(path, out _));
            ConfigManger.Config.plainTextExtensions.Add(".txt");

            var chunks = await ExtractChunksAsync(path);

            Assert.IsTrue(chunks.Count > 1);
            Assert.IsTrue(chunks.All(chunk => chunk.Length <= 254));
            Assert.IsTrue(chunks.Any(chunk => chunk.Length >= 200));
            StringAssert.Contains(string.Join(' ', chunks), "Termius connection profile");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public async Task ExtractChunksAsync_Gb18030TextFile_PreservesChineseText()
    {
        var path = CreateTemporaryPath(".txt");
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            await File.WriteAllBytesAsync(path, Encoding.GetEncoding("GB18030").GetBytes("Termius 服务器连接配置"));
            ConfigManger.Config.plainTextExtensions.Add(".txt");

            var chunks = await ExtractChunksAsync(path);

            StringAssert.Contains(string.Join(' ', chunks), "服务器连接配置");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public async Task ExtractChunksAsync_TextWithoutWhitespace_KeepsAStableChunkWindow()
    {
        var path = CreateTemporaryPath(".txt");
        try
        {
            await File.WriteAllTextAsync(path, new string('a', 2_000));
            ConfigManger.Config.plainTextExtensions.Add(".txt");

            var chunks = await ExtractChunksAsync(path);

            Assert.AreEqual(10, chunks.Count);
            Assert.IsTrue(chunks.All(chunk => chunk.Length <= 254));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public async Task ExtractChunksAsync_LongSingleToken_UsesBoundedCharacterWindows()
    {
        var path = CreateTemporaryPath(".md");
        try
        {
            await File.WriteAllTextAsync(path, new string('a', 40_000));
            Assert.IsTrue(DocumentTextExtractor.TryCreateSource(path, out var source));

            var chunks = new List<string>();
            await foreach (var chunk in DocumentTextExtractor.ExtractChunksAsync(
                               source,
                               _ => (1, null),
                               CancellationToken.None))
            {
                chunks.Add(chunk);
            }

            Assert.IsTrue(chunks.Count > 1);
            Assert.IsTrue(chunks.All(chunk => chunk.Length <= 16 * 1024));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public async Task CreateSource_UsesFileMetadataBeforeComputingContentHash()
    {
        var path = CreateTemporaryPath(".md");
        var duplicatePath = CreateTemporaryPath(".md");
        try
        {
            var preservedWriteTime = DateTime.UtcNow.AddMinutes(-5);
            await File.WriteAllTextAsync(path, "first");
            File.SetLastWriteTimeUtc(path, preservedWriteTime);
            Assert.IsTrue(DocumentTextExtractor.TryCreateSource(path, out var originalSource));
            var original = await DocumentTextExtractor.TryComputeContentHashAsync(originalSource, CancellationToken.None);
            await File.WriteAllTextAsync(duplicatePath, "first");
            File.SetLastWriteTimeUtc(duplicatePath, preservedWriteTime);
            Assert.IsTrue(DocumentTextExtractor.TryCreateSource(duplicatePath, out var duplicateSource));
            var duplicate = await DocumentTextExtractor.TryComputeContentHashAsync(duplicateSource, CancellationToken.None);

            await File.WriteAllTextAsync(path, "other");
            File.SetLastWriteTimeUtc(path, preservedWriteTime);
            Assert.IsTrue(DocumentTextExtractor.TryCreateSource(path, out var changedSource));
            var changed = await DocumentTextExtractor.TryComputeContentHashAsync(changedSource, CancellationToken.None);

            Assert.IsNotNull(original);
            Assert.IsNotNull(duplicate);
            Assert.IsNotNull(changed);
            Assert.AreEqual(
                $"{Path.GetFullPath(path)}|5|{new FileInfo(path).LastWriteTimeUtc.Ticks}",
                originalSource.SourceFingerprint);
            Assert.AreNotEqual(originalSource.SourceFingerprint, duplicateSource.SourceFingerprint);
            Assert.AreEqual(originalSource.SourceFingerprint, changedSource.SourceFingerprint);
            Assert.AreEqual(original.ContentHash, duplicate.ContentHash);
            Assert.AreNotEqual(original.ContentHash, changed.ContentHash);
        }
        finally
        {
            File.Delete(path);
            File.Delete(duplicatePath);
        }
    }

    [TestMethod]
    public async Task ExtractChunksAsync_Docx_ExtractsDocumentText()
    {
        var path = CreateTemporaryPath(".docx");
        try
        {
            using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
            {
                await WriteZipEntryAsync(
                    archive,
                    "word/document.xml",
                    "<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body><w:p><w:r><w:t>Termius SSH host</w:t></w:r></w:p></w:body></w:document>");
            }

            var chunks = await ExtractChunksAsync(path);

            StringAssert.Contains(string.Join(' ', chunks), "Termius SSH host");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public async Task ExtractChunksAsync_Xlsx_ExtractsSharedStringCells()
    {
        var path = CreateTemporaryPath(".xlsx");
        try
        {
            using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
            {
                await WriteZipEntryAsync(
                    archive,
                    "xl/sharedStrings.xml",
                    "<sst xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><si><t>Termius server inventory</t></si></sst>");
                await WriteZipEntryAsync(
                    archive,
                    "xl/worksheets/sheet1.xml",
                    "<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" />");
            }

            var chunks = await ExtractChunksAsync(path);

            StringAssert.Contains(string.Join(' ', chunks), "Termius server inventory");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public async Task ExtractChunksAsync_InvalidOpenXml_ReturnsNoChunks()
    {
        var path = CreateTemporaryPath(".docx");
        try
        {
            await File.WriteAllTextAsync(path, "not an OpenXML package");

            var chunks = await ExtractChunksAsync(path);

            Assert.AreEqual(0, chunks.Count);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public async Task ExtractChunksAsync_MalformedOpenXmlEntry_ContinuesWithOtherEntries()
    {
        var path = CreateTemporaryPath(".docx");
        try
        {
            using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
            {
                await WriteZipEntryAsync(
                    archive,
                    "word/document.xml",
                    "<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body><w:p><w:r><w:t>before malformed markup</w:t></w:r></w:p><wp:anchor /></w:body></w:document>");
                await WriteZipEntryAsync(
                    archive,
                    "word/header1.xml",
                    "<w:hdr xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:p><w:r><w:t>Termius header text</w:t></w:r></w:p></w:hdr>");
            }

            var chunks = await ExtractChunksAsync(path);
            var text = string.Join(' ', chunks);

            StringAssert.Contains(text, "before malformed markup");
            StringAssert.Contains(text, "Termius header text");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public async Task ExtractChunksAsync_InvalidPdf_ReturnsNoChunks()
    {
        var path = CreateTemporaryPath(".pdf");
        try
        {
            await File.WriteAllTextAsync(path, "not a PDF document");

            var chunks = await ExtractChunksAsync(path);

            Assert.AreEqual(0, chunks.Count);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public async Task ExtractChunksAsync_Pdf_ExtractsPageText()
    {
        var path = CreateTemporaryPath(".pdf");
        try
        {
            await File.WriteAllTextAsync(path, CreatePdf("Termius PDF connection notes"), Encoding.ASCII);

            var chunks = await ExtractChunksAsync(path);

            StringAssert.Contains(string.Join(' ', chunks), "Termius PDF connection notes");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public async Task ExtractChunksAsync_Pdf_DecodesToUnicodeCMapRanges()
    {
        var path = CreateTemporaryPath(".pdf");
        try
        {
            await File.WriteAllTextAsync(path, CreateUnicodeCMapPdf(), Encoding.ASCII);

            var chunks = await ExtractChunksAsync(path);

            Assert.AreEqual("ABCDE", string.Concat(chunks));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public void TextChunker_ExactBudget_CountsFullPrefixOnceAndKeepsOverlap()
    {
        var largeProbes = 0;
        var chunker = new DocumentTextExtractor.TextChunker(text =>
        {
            if (text.Length > 512) largeProbes++;
            return (text.Length, null);
        }, 1024);
        var input = new string('a', 976) + new string('b', 48);
        foreach (var character in input.AsSpan(0, 1023)) Assert.IsNull(chunker.Append(character));
        Assert.AreEqual(input, chunker.Append(input[^1]));
        Assert.AreEqual(1, largeProbes);
        Assert.AreEqual(new string('b', 48), chunker.Flush());
    }

    [TestMethod]
    public void TextChunker_FormatsOnlyEmittedContentAndKeepsOverlapUnformatted()
    {
        var chunker = new DocumentTextExtractor.TextChunker(text => (text.Length, null), 64,
            text => EmbeddingGemmaEmbeddingService.FormatDocument(text, "notes"));
        var input = new string('a', 16) + new string('b', 48);
        foreach (var character in input.AsSpan(0, 63)) Assert.IsNull(chunker.Append(character));
        Assert.AreEqual("title: notes | text: " + input, chunker.Append(input[^1]));
        Assert.AreEqual("title: notes | text: " + input[16..], chunker.Flush());
        Assert.IsNull(chunker.Flush());
    }

    [TestMethod]
    [DataRow(64)]
    [DataRow(80)]
    public void TextChunker_UnchangedBoundary_ReusesFormattedProbeAndOverlap(int budget)
    {
        string? candidate = null, remainder = null;
        var chunker = new DocumentTextExtractor.TextChunker(text =>
        {
            var formatted = EmbeddingGemmaEmbeddingService.FormatDocument(text, "notes");
            if (text.Length == 64) candidate ??= formatted;
            if (text.Length == 48) remainder ??= formatted;
            return (text.Length + budget - 64, formatted);
        }, budget, _ => throw new AssertFailedException("An unchanged candidate was formatted twice."));
        var input = new string('a', budget);
        foreach (var character in input.AsSpan(0, budget - 1)) Assert.IsNull(chunker.Append(character));
        var chunk = chunker.Append(input[^1]);
        Assert.AreEqual("title: notes | text: " + input[..64], chunk);
        Assert.AreSame(candidate, chunk);
        if (budget == 64) Assert.AreSame(remainder, chunker.Flush());
    }

    [TestMethod]
    public void TextChunker_TrimmedBoundary_DoesNotReuseUntrimmedProbe()
    {
        var chunker = new DocumentTextExtractor.TextChunker(text => (text.Length, text.ToString()), 64);
        foreach (var character in new string('x', 63)) Assert.IsNull(chunker.Append(character));
        Assert.AreEqual(new string('x', 63), chunker.Append(' '));
    }

    [TestMethod]
    public async Task ExtractChunksAsync_DefaultBudget_PreservesAllTextIn1024TokenChunks()
    {
        ConfigManger.Config.plainTextExtensions.Add(".txt");
        var path = CreateTemporaryPath(".txt");
        try
        {
            await File.WriteAllTextAsync(path, new string('x', 20000));
            Assert.IsTrue(DocumentTextExtractor.TryCreateSource(path, out var source));
            var chunks = new List<string>();
            await foreach (var chunk in DocumentTextExtractor.ExtractChunksAsync(
                               source, text => (text.Length + 20, null), CancellationToken.None))
                chunks.Add(chunk);
            Assert.IsTrue(chunks[0].Length > 254);
            Assert.IsTrue(chunks.All(chunk => chunk.Length + 20 <= 1024));
            Assert.IsTrue(chunks.Sum(chunk => chunk.Length) >= 20000);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public async Task ExtractChunksAsync_LongDocument_PrefersParagraphBoundaries()
    {
        var path = CreateTemporaryPath(".md");
        try
        {
            var paragraph = new string('a', 180);
            await File.WriteAllTextAsync(path, paragraph + "\n\n" + new string('b', 400));
            var chunks = await ExtractChunksAsync(path);
            Assert.AreEqual(paragraph, chunks[0]);
            Assert.IsTrue(chunks.All(chunk => chunk.Length <= 254));
            Assert.IsTrue(chunks.Any(chunk => chunk.Contains('b')));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public async Task ExtractChunksAsync_ShortDocument_PreservesParagraphsInOneChunk()
    {
        var path = CreateTemporaryPath(".md");
        try
        {
            await File.WriteAllTextAsync(path, "First paragraph.\r\n\r\nSecond paragraph.");
            var chunks = await ExtractChunksAsync(path);
            Assert.HasCount(1, chunks);
            Assert.AreEqual("First paragraph.\nSecond paragraph.", chunks[0]);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public async Task ExtractChunksAsync_TitleOverhead_DoesNotConsumeContentOverlap()
    {
        var path = CreateTemporaryPath(".md");
        try
        {
            await File.WriteAllTextAsync(path, new string('a', 400));
            Assert.IsTrue(DocumentTextExtractor.TryCreateSource(path, out var source));
            var chunks = new List<string>();
            await foreach (var chunk in DocumentTextExtractor.ExtractChunksAsync(
                               source, text => (text.Length + 80, null), CancellationToken.None, maximumTokens: 254))
                chunks.Add(chunk);
            Assert.IsTrue(chunks.All(chunk => chunk.Length + 80 <= 254));
            Assert.AreEqual(400 + 48 * (chunks.Count - 1), chunks.Sum(chunk => chunk.Length));
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static async Task<List<string>> ExtractChunksAsync(string path)
    {
        Assert.IsTrue(DocumentTextExtractor.TryCreateSource(path, out var source));
        var chunks = new List<string>();
        await foreach (var chunk in DocumentTextExtractor.ExtractChunksAsync(
                           source,
                           text => (text.Length, null),
                           CancellationToken.None,
                           maximumTokens: 254))
        {
            chunks.Add(chunk);
        }

        return chunks;
    }

    private static async Task WriteZipEntryAsync(ZipArchive archive, string name, string content)
    {
        var entry = archive.CreateEntry(name);
        await using var stream = entry.Open();
        await using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        await writer.WriteAsync(content);
    }

    private static string CreateTemporaryPath(string extension)
    {
        return Path.Combine(Path.GetTempPath(), $"kitopia-rag-{Guid.NewGuid():N}{extension}");
    }

    private static string CreatePdf(string text)
    {
        return CreatePdfWithContent($"BT /F1 16 Tf 72 720 Td ({text}) Tj ET", null);
    }

    private static string CreateUnicodeCMapPdf()
    {
        const string cmap = """
            /CIDInit /ProcSet findresource begin
            12 dict begin
            begincmap
            1 beginBFCHAR
            <0001> <0041>
            endBFCHAR
            2 beginBFRANGE
            <0002> <0003> [<0042> <0043>]
            <0004> <0005> <0044>
            endBFRANGE
            endcmap
            CMapName currentdict /CMap defineresource pop
            end
            end
            """;
        return CreatePdfWithContent("BT /F1 16 Tf 72 720 Td <00010002000300040005> Tj ET", cmap);
    }

    private static string CreatePdfWithContent(string stream, string? toUnicodeCMap)
    {
        var objects = new[]
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 5 0 R >> >> /Contents 4 0 R >>",
            $"<< /Length {Encoding.ASCII.GetByteCount(stream)} >>\nstream\n{stream}\nendstream",
            toUnicodeCMap is null
                ? "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"
                : "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /ToUnicode 6 0 R >>"
        };
        if (toUnicodeCMap is not null)
        {
            objects = [.. objects, $"<< /Length {Encoding.ASCII.GetByteCount(toUnicodeCMap)} >>\nstream\n{toUnicodeCMap}\nendstream"];
        }

        var builder = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int> { 0 };
        for (var index = 0; index < objects.Length; index++)
        {
            offsets.Add(Encoding.ASCII.GetByteCount(builder.ToString()));
            builder.Append(index + 1).Append(" 0 obj\n");
            builder.Append(objects[index]).Append("\nendobj\n");
        }

        var xrefOffset = Encoding.ASCII.GetByteCount(builder.ToString());
        builder.Append("xref\n0 ").Append(objects.Length + 1).Append("\n");
        builder.Append("0000000000 65535 f \n");
        foreach (var offset in offsets.Skip(1))
        {
            builder.Append(offset.ToString("D10")).Append(" 00000 n \n");
        }

        builder.Append("trailer\n<< /Size ").Append(objects.Length + 1).Append(" /Root 1 0 R >>\n");
        builder.Append("startxref\n").Append(xrefOffset).Append("\n%%EOF\n");
        return builder.ToString();
    }
}
