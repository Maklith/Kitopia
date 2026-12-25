using System.Reflection;
using System.Text.Json;
using KitopiaEx.CustomScenarioMethods;
using PluginCore.CustomScenario.Attribute.Scenario;

namespace KitopiaTest.CustomScenario;

[TestClass]
public sealed class FileUtilityNodeTests
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("KitopiaFileNodes-");

    [TestCleanup]
    public void Cleanup() => _root.Delete(recursive: true);

    [TestMethod]
    [DataRow("zh-CN")]
    [DataRow("en-US")]
    public void Metadata_StaticMethods_DeclareUniqueIdsAndLocalizedPorts(string culture)
    {
        using var stream = typeof(FileUtilityNodes).Assembly.GetManifestResourceStream($"KitopiaEx.lang.{culture}.json");
        Assert.IsNotNull(stream);
        var labels = JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!;
        var ids = new HashSet<string>();
        foreach (var type in new[] { typeof(FileUtilityNodes), typeof(CsvNodes) })
        {
            CheckLabel(type.GetCustomAttribute<ScenarioMethodCategoryAttribute>()!.Name);
            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                var node = method.GetCustomAttribute<ScenarioMethodAttribute>();
                Assert.IsNotNull(node, method.Name);
                Assert.IsFalse(string.IsNullOrWhiteSpace(node.Id));
                Assert.IsTrue(ids.Add(node.Id), method.Name);
                CheckLabel(node.Name);
                CheckLabel(node.Name + ".description");
                var parameters = method.GetParameters();
                Assert.AreEqual(typeof(CancellationToken), parameters[^1].ParameterType);
                foreach (var parameter in parameters[..^1])
                {
                    CheckLabel(node.GetParameterName(parameter.Name));
                    if (parameter.ParameterType != typeof(IReadOnlyList<string>))
                        Assert.IsTrue(parameter.HasDefaultValue && parameter.IsDefined(typeof(SelfInput)), parameter.Name);
                }
                if (method.ReturnType.IsDefined(typeof(AutoUnbox)))
                {
                    foreach (var property in method.ReturnType.GetProperties())
                    {
                        Assert.IsTrue(property.IsDefined(typeof(AutoUnboxProperty)));
                        CheckLabel(node.GetParameterName(property.Name));
                    }
                }
                else CheckLabel(node.GetParameterName("return"));
            }
        }
        Assert.AreEqual(16, ids.Count);

        void CheckLabel(string key) => Assert.IsFalse(string.IsNullOrWhiteSpace(labels[key]), key);
    }

    [TestMethod]
    public async Task Properties_SizeAndLineReads_UseFileMetadataAndOneBasedLines()
    {
        var nested = _root.CreateSubdirectory("nested");
        var file = Path.Combine(nested.FullName, "data.txt");
        await File.WriteAllTextAsync(file, "first\r\n\n第三行");
        await File.WriteAllBytesAsync(Path.Combine(_root.FullName, "extra"), [1, 2, 3]);
        var properties = FileUtilityNodes.GetFileProperties(file);
        Assert.AreEqual("data.txt", properties.Name);
        Assert.AreEqual(".txt", properties.Extension);
        Assert.AreEqual((double)new FileInfo(file).Length, properties.Bytes);
        Assert.AreEqual(File.GetCreationTimeUtc(file).ToString("O"), FileUtilityNodes.CreationTime(file));
        Assert.AreEqual(properties.CreatedUtc, FileUtilityNodes.CreationTime(file));
        Assert.AreEqual(new FileLifecycleNodes().ModifiedTime(file), properties.ModifiedUtc);
        Assert.AreEqual(properties.Bytes + 3, FileUtilityNodes.DirectorySize(_root.FullName));
        Assert.AreEqual("first", await FileUtilityNodes.ReadLine(file));
        Assert.AreEqual("", await FileUtilityNodes.ReadLine(file, 2, "missing"));
        Assert.AreEqual("第三行", await FileUtilityNodes.ReadLine(file, 3));
        Assert.AreEqual("missing", await FileUtilityNodes.ReadLine(file, 4, "missing"));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => FileUtilityNodes.ReadLine(file, 0));
        Assert.Throws<IOException>(() => FileUtilityNodes.GetFileProperties(Path.Combine(_root.FullName, "missing")));
    }

    [TestMethod]
    public void Paths_ResolveNamesAndDirectories_WithoutReservingAnUnusedName()
    {
        var name = "a.tar.gz";
        var path = FileUtilityNodes.AbsolutePath(name, _root.FullName);
        Assert.AreEqual(Path.Combine(_root.FullName, name), path);
        Assert.AreEqual(name, FileUtilityNodes.RelativePath(path, _root.FullName));
        Assert.AreEqual("directory", FileUtilityNodes.PathType(_root.FullName));
        Assert.AreEqual("missing", FileUtilityNodes.PathType(path));
        Assert.AreEqual(path, FileUtilityNodes.AvailableName(path));
        File.WriteAllText(path, "original");
        _root.CreateSubdirectory("a.tar_2.gz");
        var available = FileUtilityNodes.AvailableName(path);
        Assert.AreEqual(Path.Combine(_root.FullName, "a.tar_3.gz"), available);
        Assert.IsFalse(Path.Exists(available));
        var dotFile = Path.Combine(_root.FullName, ".env");
        File.WriteAllText(dotFile, "settings");
        Assert.AreEqual(dotFile + "_2", FileUtilityNodes.AvailableName(dotFile));
        Assert.AreEqual("file", FileUtilityNodes.PathType(path));
        Assert.AreEqual(Path.GetTempPath(), FileUtilityNodes.CommonDirectory("TEMP"));
        Assert.Throws<ArgumentOutOfRangeException>(() => FileUtilityNodes.CommonDirectory("unknown"));
    }

    [TestMethod]
    public void TemporaryPaths_CreatedIndependently_AreEmptyAndCallerOwned()
    {
        var file = FileUtilityNodes.CreateTempFile();
        try
        {
            Assert.AreEqual(0L, new FileInfo(file).Length);
            var directory = FileUtilityNodes.CreateTempDirectory();
            try { Assert.IsEmpty(Directory.GetFileSystemEntries(directory)); }
            finally { Directory.Delete(directory); }
        }
        finally { File.Delete(file); }
    }

    [TestMethod]
    public async Task CopyMany_PreflightsNamesAndConflicts_ThenReturnsInputOrder()
    {
        var first = Path.Combine(_root.FullName, "a.txt");
        var second = Path.Combine(_root.FullName, "b.txt");
        var duplicate = Path.Combine(_root.CreateSubdirectory("other").FullName, "a.txt");
        var target = Path.Combine(_root.FullName, "output");
        File.WriteAllText(first, "first");
        File.WriteAllText(second, "second");
        File.WriteAllText(duplicate, "duplicate");
        await Assert.ThrowsAsync<IOException>(() => FileUtilityNodes.CopyMany([first, duplicate], target));
        await Assert.ThrowsAsync<IOException>(() => FileUtilityNodes.CopyMany([first, target], target));
        await Assert.ThrowsAsync<OperationCanceledException>(() => FileUtilityNodes.CopyMany([first], target, new CancellationToken(true)));
        Assert.IsFalse(Path.Exists(target));
        var copied = await FileUtilityNodes.CopyMany([second, first], target);
        CollectionAssert.AreEqual(new[] { Path.Combine(target, "b.txt"), Path.Combine(target, "a.txt") }, copied.ToArray());
        Assert.AreEqual("second", File.ReadAllText(copied[0]));
        Assert.AreEqual("first", File.ReadAllText(first));
        File.Delete(copied[0]);
        await Assert.ThrowsAsync<IOException>(() => FileUtilityNodes.CopyMany([second, duplicate], target));
        CollectionAssert.AreEqual(new[] { copied[1] }, Directory.GetFileSystemEntries(target));
        Assert.AreEqual("first", File.ReadAllText(copied[1]));
    }

    [TestMethod]
    public async Task CopyDirectory_PreservesEmptyChildren_RejectsNestedAndExistingDestinations()
    {
        var source = _root.CreateSubdirectory("source");
        source.CreateSubdirectory("empty");
        var file = Path.Combine(source.CreateSubdirectory("sub").FullName, "item");
        File.WriteAllText(file, "content");
        var nested = Path.Combine(source.FullName, "copy");
        await Assert.ThrowsAsync<IOException>(() => FileUtilityNodes.CopyDirectory(source.FullName, nested));
        Assert.IsFalse(Path.Exists(nested));
        var target = Path.Combine(_root.FullName, "source-copy");
        Assert.AreEqual(target, await FileUtilityNodes.CopyDirectory(source.FullName, target));
        Assert.IsTrue(Directory.Exists(Path.Combine(target, "empty")));
        Assert.AreEqual("content", File.ReadAllText(Path.Combine(target, "sub", "item")));
        await Assert.ThrowsAsync<IOException>(() => FileUtilityNodes.CopyDirectory(source.FullName, target));
    }

    [TestMethod]
    public async Task Links_RejectCyclesAndLinkedParents_WithoutWritingThroughThem()
    {
        var source = _root.CreateSubdirectory("source").FullName;
        var link = Path.Combine(source, "cycle");
        try { Directory.CreateSymbolicLink(link, source); }
        catch (Exception e) when (e is UnauthorizedAccessException or PlatformNotSupportedException || OperatingSystem.IsWindows() && e is IOException)
        {
            Assert.Inconclusive($"Cannot create symbolic links: {e.Message}");
        }
        Assert.AreEqual("link", FileUtilityNodes.PathType(link));
        Assert.Throws<IOException>(() => FileUtilityNodes.DirectorySize(source));
        var target = Path.Combine(_root.FullName, "copy");
        await Assert.ThrowsAsync<IOException>(() => FileUtilityNodes.CopyDirectory(source, target));
        await Assert.ThrowsAsync<IOException>(() => CsvNodes.WriteCsv(["[\"x\"]"], Path.Combine(link, "out.csv")));
        Assert.IsFalse(Path.Exists(target));
        Assert.IsFalse(Path.Exists(Path.Combine(source, "out.csv")));
    }

    [TestMethod]
    public async Task WaitForFileWritten_RequiresReadableStableSamples_AndHonorsCancellation()
    {
        var path = Path.Combine(_root.FullName, "data");
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => FileUtilityNodes.WaitForFileWritten(path, 0));
        Assert.IsFalse(await FileUtilityNodes.WaitForFileWritten(path, 10, 30));
        using (File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            Assert.IsFalse(await FileUtilityNodes.WaitForFileWritten(path, 10, 80));
        Assert.IsTrue(await FileUtilityNodes.WaitForFileWritten(path, 20, 5000));
        Assert.IsFalse(await FileUtilityNodes.WaitForFileWritten(path, 1000, 20));
        using var stop = new CancellationTokenSource();
        var wait = FileUtilityNodes.WaitForFileWritten(path, 5000, 10000, stop.Token);
        stop.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => wait);
    }

    [TestMethod]
    public async Task Csv_QuotedFieldsNewlinesAndEmptyCells_RoundTripThroughListAndJsonNodes()
    {
        var path = Path.Combine(_root.FullName, "source.csv");
        var field = new string('x', 4094);
        await File.WriteAllTextAsync(path, $"\"{field}\"\"end\",b\r\n\"a,b\",\"line1\r\nline2\",\"\"\n\n中文,tail,");
        var rows = await CsvNodes.ReadCsv(path);
        var list = new ListNodes();
        var json = new JsonNodes();
        Assert.AreEqual(4, list.Count(rows));
        CollectionAssert.AreEqual(new[] { field + "\"end", "b" }, json.ParseArray(list.At(rows)).ToArray());
        CollectionAssert.AreEqual(new[] { "a,b", "line1\r\nline2", "" }, json.ParseArray(list.At(rows, 1)).ToArray());
        CollectionAssert.AreEqual(new[] { "" }, json.ParseArray(rows[2]).ToArray());
        CollectionAssert.AreEqual(new[] { "中文", "tail", "" }, json.ParseArray(rows[3]).ToArray());
        var output = Path.Combine(_root.FullName, "copy.csv");
        Assert.AreEqual(output, await CsvNodes.WriteCsv(rows, output));
        CollectionAssert.AreEqual(rows.ToArray(), (await CsvNodes.ReadCsv(output)).ToArray());
        await Assert.ThrowsAsync<IOException>(() => CsvNodes.WriteCsv([], output));
        CollectionAssert.AreEqual(rows.ToArray(), (await CsvNodes.ReadCsv(output)).ToArray());
    }

    [TestMethod]
    public async Task Csv_InvalidQuotingOrRowsAndCancellation_DoNotPublishPartialOutput()
    {
        var input = Path.Combine(_root.FullName, "bad.csv");
        foreach (var text in new[] { "\"unclosed", "bad\"quote", "\"ok\"extra" })
        {
            await File.WriteAllTextAsync(input, text);
            await Assert.ThrowsAsync<InvalidDataException>(() => CsvNodes.ReadCsv(input));
        }
        var output = Path.Combine(_root.FullName, "new.csv");
        await Assert.ThrowsAsync<InvalidDataException>(() => CsvNodes.WriteCsv(["[\"a\"]", "[null]"], output));
        await Assert.ThrowsAsync<JsonException>(() => CsvNodes.WriteCsv(["[1]"], output));
        await Assert.ThrowsAsync<OperationCanceledException>(() => CsvNodes.WriteCsv([], output, new CancellationToken(true)));
        CollectionAssert.AreEqual(new[] { input }, _root.GetFileSystemInfos().Select(entry => entry.FullName).ToArray());
    }
}
