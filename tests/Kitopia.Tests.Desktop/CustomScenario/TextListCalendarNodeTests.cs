using System.Reflection;
using System.Text;
using System.Text.Json;
using KitopiaEx.CustomScenarioMethods;
using PluginCore.CustomScenario.Attribute.Scenario;

namespace KitopiaTest.CustomScenario;

[TestClass]
public sealed class TextListCalendarNodeTests
{
    [TestMethod]
    [DataRow("zh-CN")]
    [DataRow("en-US")]
    public void Metadata_DiscoverableStaticNodes_HaveLocalizedPortsAndDescriptions(string culture)
    {
        Type[] types = [typeof(TextListNodes), typeof(TextProcessingNodes), typeof(CharsetNodes), typeof(CalendarNodes)];
        using var stream = typeof(TextListNodes).Assembly.GetManifestResourceStream($"KitopiaEx.lang.{culture}.json");
        Assert.IsNotNull(stream);
        var labels = JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var type in types)
        {
            Assert.IsTrue(type.IsPublic && !type.IsAbstract);
            var category = type.GetCustomAttribute<ScenarioMethodCategoryAttribute>()!;
            Assert.IsFalse(string.IsNullOrWhiteSpace(labels[category.Name]));
            var methods = type.GetMethods(BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.Static);
            Assert.IsNotEmpty(methods);
            foreach (var method in methods)
            {
                var node = method.GetCustomAttribute<ScenarioMethodAttribute>();
                Assert.IsNotNull(node, method.Name);
                Assert.IsFalse(string.IsNullOrWhiteSpace(node.Id));
                Assert.IsTrue(ids.Add(node.Id!), method.Name);
                Assert.IsFalse(string.IsNullOrWhiteSpace(labels[node.Name]));
                Assert.IsFalse(string.IsNullOrWhiteSpace(labels[node.Name + ".description"]));
                Assert.IsFalse(string.IsNullOrWhiteSpace(labels[node.GetParameterName("return")]));
                var parameters = method.GetParameters();
                Assert.AreEqual(typeof(CancellationToken), parameters[^1].ParameterType);
                foreach (var parameter in parameters)
                {
                    Assert.IsFalse(string.IsNullOrWhiteSpace(labels[node.GetParameterName(parameter.Name)]));
                    if (parameter.ParameterType == typeof(IReadOnlyList<string>) ||
                        parameter.ParameterType == typeof(Dictionary<string, object>)) continue;
                    Assert.IsTrue(parameter.HasDefaultValue);
                    if (parameter.ParameterType != typeof(CancellationToken)) Assert.IsTrue(parameter.IsDefined(typeof(SelfInput)));
                }
            }
        }
    }

    [TestMethod]
    public void Lists_MixedCaseAndDuplicates_KeepFirstSpellingAndSourceOrder()
    {
        string[] left = ["b.txt", "A.txt", "B.txt", "A.txt"];
        string[] right = ["a.txt", "c.txt"];
        CollectionAssert.AreEqual(new[] { "b.txt", "A.txt", "B.txt", "A.txt", "a.txt", "c.txt" },
            TextListNodes.Merge(left, right).ToArray());
        CollectionAssert.AreEqual(new[] { "b.txt", "A.txt" }, TextListNodes.Distinct(left, true).ToArray());
        CollectionAssert.AreEqual(new[] { "b.txt" }, TextListNodes.Except(left, right, true).ToArray());
        CollectionAssert.AreEqual(new[] { "A.txt" }, TextListNodes.Intersect(left, right, true).ToArray());
        Assert.IsEmpty(TextListNodes.Intersect(left, right));
        Assert.IsTrue(TextListNodes.Contains(left, "a.txt", true));
        Assert.IsFalse(TextListNodes.Contains(left, ".txt"));
        Assert.AreEqual(1, TextListNodes.IndexOf(left, "A.txt"));
        Assert.AreEqual(-1, TextListNodes.IndexOf([], "A.txt"));
        CollectionAssert.AreEqual(new[] { "A.txt", "B.txt", "A.txt", "b.txt" }, TextListNodes.Reverse(left).ToArray());
        Assert.AreEqual("b.txt", TextListNodes.First(left));
        Assert.AreEqual("A.txt", TextListNodes.Last(left));
        Assert.AreEqual("none", TextListNodes.First([], "none"));
        Assert.AreEqual("none", TextListNodes.Last([], "none"));
    }

    [TestMethod]
    public void Sort_ThreeModesAndBothDirections_AreStableAndDoNotMutateInput()
    {
        string[] paths = ["file10", "file2", "file1"];
        CollectionAssert.AreEqual(new[] { "file1", "file2", "file10" }, TextListNodes.Sort(paths).ToArray());
        CollectionAssert.AreEqual(paths, TextListNodes.Sort(paths, descending: true).ToArray());
        CollectionAssert.AreEqual(new[] { "file1", "file10", "file2" }, TextListNodes.Sort(paths, "text").ToArray());
        CollectionAssert.AreEqual(new[] { "file2", "file10", "file1" }, TextListNodes.Sort(paths, "text", true).ToArray());
        string[] numbers = ["10", "-2.5", "02", "2"];
        CollectionAssert.AreEqual(new[] { "-2.5", "02", "2", "10" }, TextListNodes.Sort(numbers, "number").ToArray());
        CollectionAssert.AreEqual(new[] { "10", "02", "2", "-2.5" }, TextListNodes.Sort(numbers, "numeric", true).ToArray());
        Assert.ThrowsExactly<FormatException>(() => TextListNodes.Sort(["not a number"], "number"));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => TextListNodes.Sort([], "bad"));
    }

    [TestMethod]
    public void SliceAndGroups_OverrunsAndEscapedStrings_RoundTripThroughExistingJsonNode()
    {
        string[] items = ["a,\"b", "\n", "", "C:\\folder\\路径", "null"];
        CollectionAssert.AreEqual(items[2..], TextListNodes.Slice(items, 2, int.MaxValue).ToArray());
        Assert.IsEmpty(TextListNodes.Slice(items, int.MaxValue));
        Assert.IsEmpty(TextListNodes.Slice(items, 0, 0));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => TextListNodes.Slice(items, -1));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => TextListNodes.Slice(items, length: -2));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => TextListNodes.Chunk(items, 0));
        Assert.IsEmpty(TextListNodes.Chunk([]));
        var json = new JsonNodes();
        var groups = TextListNodes.Chunk(items, 2);
        Assert.HasCount(3, groups);
        CollectionAssert.AreEqual(items, groups.SelectMany(group => json.ParseArray(group)).ToArray());
        CollectionAssert.AreEqual(items, json.ParseArray(TextListNodes.ToJsonArray(items)).ToArray());
        Assert.AreEqual("[]", TextListNodes.ToJsonArray([]));
    }

    [TestMethod]
    public void Sample_WithoutReplacement_ClampsToAvailablePositions()
    {
        string[] items = ["one", "two", "three", "four"];
        var sample = TextListNodes.Sample(items, 3);
        Assert.HasCount(3, sample.Distinct().ToArray());
        CollectionAssert.IsSubsetOf(sample.ToArray(), items);
        CollectionAssert.AreEquivalent(new[] { "a", "a", "b" }, TextListNodes.Sample(["a", "a", "b"], int.MaxValue).ToArray());
        Assert.IsEmpty(TextListNodes.Sample(items, 0));
        Assert.IsEmpty(TextListNodes.Sample([]));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => TextListNodes.Sample(items, -1));
    }

    [TestMethod]
    public void TextIndexes_CombiningAndSupplementaryCharacters_AgreeWithSubstringAndPadding()
    {
        const string text = "e\u0301\U00020000Ab";
        Assert.AreEqual(4, TextProcessingNodes.Length(text));
        Assert.AreEqual(-1, TextProcessingNodes.IndexOf(text, "e"));
        Assert.AreEqual(0, TextProcessingNodes.IndexOf("", ""));
        var index = TextProcessingNodes.IndexOf(text, "ab", true);
        Assert.AreEqual(2, index);
        Assert.AreEqual("Ab", new TextNodes().Substring(text, index));
        Assert.AreEqual("00" + text, TextProcessingNodes.Pad(text, 6));
        Assert.AreEqual("a\U00020000", TextProcessingNodes.Pad("a", 2, "\U00020000", true));
        Assert.AreEqual(text, TextProcessingNodes.Pad(text, 1));
        Assert.ThrowsExactly<ArgumentException>(() => TextProcessingNodes.Pad(text, padding: "ab"));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => TextProcessingNodes.Pad(text, int.MaxValue));
    }

    [TestMethod]
    public void TextOperations_MarkersWhitespaceAndCase_PreserveMeaningfulContent()
    {
        Assert.AreEqual("AB", TextProcessingNodes.Upper("aB"));
        Assert.AreEqual("ab", TextProcessingNodes.Lower("aB"));
        Assert.IsTrue(TextProcessingNodes.StartsWith("Example.txt", "ex", true));
        Assert.IsFalse(TextProcessingNodes.EndsWith("Example.txt", "TXT"));
        Assert.AreEqual("first", TextProcessingNodes.Between("][first][second]"));
        Assert.AreEqual("", TextProcessingNodes.Between("[]", fallback: "missing"));
        Assert.AreEqual("missing", TextProcessingNodes.Between("[", fallback: "missing"));
        Assert.ThrowsExactly<ArgumentException>(() => TextProcessingNodes.Between("[]", start: ""));
        const string lines = "\r\n  one\r \t\n\u3000\r\ntwo \n";
        Assert.AreEqual("  one\ntwo ", TextProcessingNodes.RemoveBlankLines(lines));
        Assert.AreEqual("one two", TextProcessingNodes.CollapseWhitespace(lines));
    }

    [TestMethod]
    public void Templates_JsonAndFileNames_ExpandOnceWithoutChangingUnknownKeys()
    {
        var values = new JsonNodes().Parse("""{"name":"{total}","total":12}""");
        Assert.AreEqual("{total}: 12 {missing}", TextProcessingNodes.NamedTemplate(values, "{name}: {total} {missing}"));
        Assert.AreEqual("{index}_007.png", TextProcessingNodes.FileNameTemplate("{index}.png", index: 7));
        Assert.ThrowsExactly<ArgumentException>(() => TextProcessingNodes.FileNameTemplate("a.txt", "{bad}"));
    }

    [TestMethod]
    public void Extractors_MixedText_ReturnOrderedStringsWithoutNetworkCalls()
    {
        CollectionAssert.AreEqual(new[] { "https://example.org/a?q=1", "HTTP://example.com" },
            TextProcessingNodes.ExtractUrls("（https://example.org/a?q=1），HTTP://example.com. ftp://example.org https://u:p@example.net").ToArray());
        CollectionAssert.AreEqual(new[] { "https://[::1]", "https://example.org/page(a)" },
            TextProcessingNodes.ExtractUrls("https://[::1] (https://example.org/page(a)).").ToArray());
        CollectionAssert.AreEqual(new[] { "-12.5", "007", "+.3E-4" },
            TextProcessingNodes.ExtractNumbers("x=-12.5, id:007 rate=+.3E-4").ToArray());
        Assert.IsEmpty(TextProcessingNodes.ExtractNumbers("none"));
    }

    [TestMethod]
    [DataRow("GBK", "D6D0CEC4")]
    [DataRow("UTF-8", "E4B8ADE69687")]
    [DataRow("UTF-16LE", "2D4E8765")]
    [DataRow("UTF-16BE", "4E2D6587")]
    public void Charset_KnownBytes_EncodeAndDecodeWithoutPreamble(string encoding, string hex)
    {
        Assert.AreEqual(hex, CharsetNodes.EncodeHex("中文", encoding));
        Assert.AreEqual("中文", CharsetNodes.DecodeHex(hex, encoding));
    }

    [TestMethod]
    public async Task Charset_CreateThenRead_TranscodesActualFilesAndRejectsLossOrOverwrite()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var source = Path.Combine(root.FullName, "source.txt");
            var target = Path.Combine(root.FullName, "target.txt");
            await File.WriteAllTextAsync(source, "中文", Encoding.UTF8);
            var text = await CharsetNodes.ReadEncodedText(source, "UTF-8");
            Assert.AreEqual("中文", text);
            await Assert.ThrowsAsync<EncoderFallbackException>(() => CharsetNodes.CreateEncodedText(target, "\U00020000"));
            Assert.IsFalse(File.Exists(target));
            Assert.AreEqual(target, await CharsetNodes.CreateEncodedText(target, text));
            await Assert.ThrowsAsync<IOException>(() => CharsetNodes.CreateEncodedText(target, "other"));
            Assert.AreEqual("D6D0CEC4", Convert.ToHexString(await File.ReadAllBytesAsync(target)));
            Assert.AreEqual(text, await CharsetNodes.ReadEncodedText(target));
            await Assert.ThrowsAsync<DecoderFallbackException>(() => CharsetNodes.ReadEncodedText(target, "UTF-8"));
            Assert.ThrowsExactly<DecoderFallbackException>(() => CharsetNodes.DecodeHex("81", "GBK"));
            Assert.ThrowsExactly<FormatException>(() => CharsetNodes.DecodeHex("0"));
            Assert.ThrowsExactly<ArgumentException>(() => CharsetNodes.EncodeHex("a", "unsupported"));
            Assert.HasCount(2, root.GetFiles());
        }
        finally { root.Delete(true); }
    }

    [TestMethod]
    public void Calendar_OffsetWeekendAndUnixBoundaries_PreserveTheSpecifiedInstant()
    {
        Assert.AreEqual(1, CalendarNodes.Weekday("2024-01-01T00:30:00+14:00"));
        Assert.AreEqual(7, CalendarNodes.Weekday("2023-12-31"));
        Assert.IsTrue(CalendarNodes.IsWorkday("2024-01-01"));
        Assert.IsFalse(CalendarNodes.IsWorkday("2024-01-06"));
        Assert.AreEqual(0d, CalendarNodes.ToUnix("1970-01-01T08:00:00+08:00"));
        Assert.AreEqual(-1d, CalendarNodes.ToUnix("1969-12-31T23:59:59.999Z"));
        Assert.AreEqual(-1d, CalendarNodes.ToUnix(CalendarNodes.FromUnix(-1, true), true));
        Assert.AreEqual(1_700_000_000_123d, CalendarNodes.ToUnix(CalendarNodes.FromUnix(1_700_000_000_123d, true), true));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => CalendarNodes.FromUnix(0.5));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => CalendarNodes.FromUnix(double.NaN));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => CalendarNodes.FromUnix(253402300800d));
    }

    [TestMethod]
    public void NextTime_EqualOrLater_RollsForwardWithFixedOffset()
    {
        const string format = "yyyy-MM-dd HH:mm:ss zzz";
        Assert.AreEqual("2024-02-29 09:00:01 +08:00", CalendarNodes.NextTime("09:00:01", "2024-02-29T09:00:00+08:00", format));
        Assert.AreEqual("2024-03-01 09:00:00 +08:00", CalendarNodes.NextTime("09:00", "2024-02-29T09:00:00+08:00", format));
        Assert.AreEqual("2025-01-01 00:00:00 -03:00", CalendarNodes.NextTime("00:00", "2024-12-31T23:59:59-03:00", format));
        Assert.ThrowsExactly<FormatException>(() => CalendarNodes.NextTime("24:00", "2024-01-01"));
    }

    [TestMethod]
    public async Task Nodes_CanceledBeforeInvocation_StopBeforeValidationOrFileAccess()
    {
        var ct = new CancellationToken(true);
        Assert.ThrowsExactly<OperationCanceledException>(() => TextListNodes.Sort([], "invalid", ct: ct));
        Assert.ThrowsExactly<OperationCanceledException>(() => TextListNodes.Except([], [], ct: ct));
        Assert.ThrowsExactly<OperationCanceledException>(() => TextListNodes.Sample([], 0, ct));
        Assert.ThrowsExactly<OperationCanceledException>(() => TextProcessingNodes.ExtractNumbers(ct: ct));
        Assert.ThrowsExactly<OperationCanceledException>(() => CalendarNodes.NextTime("invalid", ct: ct));
        Assert.ThrowsExactly<OperationCanceledException>(() => CharsetNodes.EncodeHex(encoding: "bad", ct: ct));
        await Assert.ThrowsAsync<OperationCanceledException>(() => CharsetNodes.ReadEncodedText(ct: ct));
        await Assert.ThrowsAsync<OperationCanceledException>(() => CharsetNodes.CreateEncodedText(ct: ct));
    }
}
