using System.Reflection;
using System.Text;
using System.Text.Json;
using KitopiaEx.CustomScenarioMethods;
using Microsoft.Extensions.DependencyInjection;
using OpenCvSharp;
using PluginCore;
using PluginCore.CustomScenario.Attribute.Scenario;
using SharpHook.Testing;
using PluginHost = PluginCore.Kitopia;

namespace KitopiaTest.CustomScenario;

[TestClass]
public sealed class AdditionalUtilityNodeTests
{
    [TestMethod]
    [DataRow("zh-CN")]
    [DataRow("en-US")]
    public void NodeMetadata_AllAdditionalNodes_HaveLabelsDescriptionsAndEditableDefaults(string language)
    {
        Type[] types = [typeof(DesktopInteractionNodes), typeof(FileManagementNodes), typeof(MouseNodes),
            typeof(TextEncodingNodes), typeof(MathNodes), typeof(WaitDebugNodes)];
        using var stream = typeof(MathNodes).Assembly.GetManifestResourceStream($"KitopiaEx.lang.{language}.json");
        Assert.IsNotNull(stream);
        var labels = JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var type in types)
        {
            var category = type.GetCustomAttribute<ScenarioMethodCategoryAttribute>();
            Assert.IsNotNull(category);
            Assert.IsFalse(string.IsNullOrWhiteSpace(labels[category.Name]));
            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                var node = method.GetCustomAttribute<ScenarioMethodAttribute>();
                Assert.IsNotNull(node, method.Name);
                Assert.IsFalse(string.IsNullOrWhiteSpace(node.Id));
                Assert.IsTrue(ids.Add(node.Id), node.Id);
                Assert.IsFalse(string.IsNullOrWhiteSpace(labels[node.Name]));
                Assert.IsFalse(string.IsNullOrWhiteSpace(labels[node.Name + ".description"]));
                var parameters = method.GetParameters();
                Assert.IsTrue(parameters.Length > 0, method.Name);
                Assert.AreEqual(typeof(CancellationToken), parameters[^1].ParameterType, method.Name);
                Assert.AreEqual("ct", parameters[^1].Name, method.Name);
                Assert.IsTrue(parameters[^1].HasDefaultValue, method.Name);
                foreach (var parameter in parameters[..^1])
                {
                    Assert.IsFalse(string.IsNullOrWhiteSpace(labels[node.GetParameterName(parameter.Name)]));
                    if (parameter.ParameterType == typeof(IReadOnlyList<string>)) continue;
                    Assert.IsTrue(parameter.HasDefaultValue && parameter.IsDefined(typeof(SelfInput)), parameter.Name);
                }
                if (method.ReturnType != typeof(void) && method.ReturnType != typeof(Task))
                    Assert.IsFalse(string.IsNullOrWhiteSpace(labels[node.GetParameterName("return")]));
            }
        }
    }

    [TestMethod]
    public async Task BatchRenameFiles_ValidatesWholeListBeforeMovingAndReturnsNewPaths()
    {
        var root = Directory.CreateTempSubdirectory("KitopiaRename-");
        try
        {
            var files = new FileManagementNodes();
            var a = Path.Combine(root.FullName, "a.txt");
            var b = Path.Combine(root.FullName, "b.txt");
            await File.WriteAllTextAsync(a, "first");
            await File.WriteAllTextAsync(b, "second");
            await Assert.ThrowsAsync<IOException>(() => files.BatchRenameFiles([a, b], baseName: "same"));
            await Assert.ThrowsAsync<IOException>(() => files.BatchRenameFiles([a, root.FullName], prefix: "new_"));
            await Assert.ThrowsAsync<OperationCanceledException>(() => files.BatchRenameFiles([a, b], prefix: "new_",
                ct: new CancellationToken(true)));
            CollectionAssert.AreEquivalent(new[] { a, b }, Directory.GetFiles(root.FullName));
            var renamed = await files.BatchRenameFiles([b, a], prefix: "new_", addNumber: true, numberDigits: 2);
            Assert.AreEqual("new_b_01.txt", Path.GetFileName(renamed[0]));
            Assert.AreEqual("new_a_02.txt", Path.GetFileName(renamed[1]));
            Assert.AreEqual("second", await File.ReadAllTextAsync(renamed[0]));
            Assert.AreEqual("first", await File.ReadAllTextAsync(renamed[1]));
        }
        finally { root.Delete(true); }
    }

    [TestMethod]
    public void Traverse_NestedFolders_FiltersByNameWithoutLosingOrderOrDuplicates()
    {
        var root = Directory.CreateTempSubdirectory("KitopiaTraverse-");
        try
        {
            var files = new FileManagementNodes();
            var nested = root.CreateSubdirectory("child").FullName;
            var first = Path.Combine(root.FullName, "a.txt");
            var second = Path.Combine(nested, "b.TXT");
            File.WriteAllText(first, "a");
            File.WriteAllText(second, "b");
            File.WriteAllText(Path.Combine(nested, "c.md"), "c");
            CollectionAssert.AreEqual(new[] { first, second }, files.Traverse(root.FullName, "*.txt").ToArray());
            CollectionAssert.AreEqual(new[] { first }, files.Traverse(root.FullName, recursive: false).ToArray());
            CollectionAssert.AreEqual(new[] { nested }, files.Traverse(root.FullName, folders: true).ToArray());
            CollectionAssert.AreEqual(new[] { second, first, second }, files.FilterPaths([second, first, nested, second]).ToArray());
            CollectionAssert.AreEqual(new[] { first }, files.FilterPaths([second, first], "?.txt", false).ToArray());
            Assert.ThrowsExactly<OperationCanceledException>(() => files.Traverse(root.FullName, ct: new CancellationToken(true)));
        }
        finally
        {
            root.Delete(true);
        }
    }

    [TestMethod]
    public void MoveAndRename_ExistingTargetsOrInvalidNames_PreserveBothItems()
    {
        var root = Directory.CreateTempSubdirectory("KitopiaMove-");
        try
        {
            var files = new FileManagementNodes();
            var folder = root.CreateSubdirectory("target").FullName;
            var source = Path.Combine(root.FullName, "source.txt");
            var target = Path.Combine(root.FullName, "target.txt");
            File.WriteAllText(source, "source");
            File.WriteAllText(target, "target");
            Assert.ThrowsExactly<IOException>(() => files.Move(source, target));
            Assert.ThrowsExactly<IOException>(() => files.Rename(source, "target.txt"));
            Assert.ThrowsExactly<ArgumentException>(() => files.Rename(source, "../outside.txt"));
            Assert.ThrowsExactly<ArgumentException>(() => files.Rename(source, Path.Combine(folder, "inside.txt")));
            Assert.AreEqual("source", File.ReadAllText(source));
            Assert.AreEqual("target", File.ReadAllText(target));
            var moved = Path.Combine(folder, "moved.txt");
            Assert.ThrowsExactly<OperationCanceledException>(() => files.Move(source, moved, new CancellationToken(true)));
            Assert.AreEqual(moved, files.Move(source, moved));
            Assert.IsFalse(File.Exists(source));
            var renamed = files.Rename(folder + Path.DirectorySeparatorChar, "renamed");
            Assert.AreEqual(Path.Combine(root.FullName, "renamed"), renamed);
            Assert.AreEqual("source", File.ReadAllText(Path.Combine(renamed, "moved.txt")));
        }
        finally
        {
            root.Delete(true);
        }
    }

    [TestMethod]
    public void TextEncoding_UnicodeAndReservedCharacters_RoundTripWithoutDoubleDecoding()
    {
        var text = new TextEncodingNodes();
        const string input = "\u6587\u672c +/%20?&=";
        Assert.AreEqual(input, text.DecodeBase64(text.EncodeBase64(input)));
        Assert.ThrowsExactly<FormatException>(() => text.DecodeBase64("!"));
        Assert.ThrowsExactly<DecoderFallbackException>(() => text.DecodeBase64("/w=="));
        Assert.AreEqual(input, text.DecodeUriComponent(text.EncodeUriComponent(input)));
        Assert.AreEqual("+ %20", text.DecodeUriComponent("+%20%2520"));
        Assert.AreEqual("{B}:A", text.Format("{{{1}}}:{0}", "A", "B"));
    }

    [TestMethod]
    public void Math_Boundaries_RespectExclusiveMaximumAndRoundAwayFromZero()
    {
        var math = new MathNodes();
        Assert.AreEqual(-3, math.RandomInteger(-3, -2));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => math.RandomInteger(1, 1));
        Assert.AreEqual(0d, math.Clamp(-4));
        Assert.AreEqual(2d, math.Clamp(3, -2, 2));
        Assert.AreEqual(-3d, math.Round(-2.5));
        Assert.AreEqual(1.3, math.Round(1.25, 1));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => math.Round(0, 16));
    }

    [TestMethod]
    public async Task WaitForPath_ImmediateCheckAndCancellation_DoNotWaitForTimeout()
    {
        var wait = new WaitDebugNodes();
        var missing = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Assert.IsTrue(await wait.WaitForPath(Path.GetTempPath(), 0));
        Assert.IsFalse(await wait.WaitForPath(missing, 0));
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() => wait.WaitForPath(missing, -1));
        using var cancellation = new CancellationTokenSource();
        var waiting = wait.WaitForPath(missing, 60000, cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [TestMethod]
    public void Mouse_ValidAndInvalidInputs_EmitOnlyExpectedSimulatedEvents()
    {
        using var simulator = new TestGlobalHook { RaiseMouseClicked = false };
        var mouse = new MouseNodes(simulator);
        mouse.Move(-10, 20);
        mouse.Click(2);
        mouse.Scroll();
        Assert.AreEqual(4, simulator.SimulatedEvents.Count());
        Assert.ThrowsExactly<OverflowException>(() => mouse.Move(32768));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => mouse.Click(0));
        Assert.ThrowsExactly<OperationCanceledException>(() => mouse.Scroll(ct: new CancellationToken(true)));
        Assert.AreEqual(4, simulator.SimulatedEvents.Count());
    }

    [TestMethod]
    [DoNotParallelize]
    public async Task Clipboard_ImageOwnershipAndEmptyFileList_DoNotTouchSystemClipboard()
    {
        var original = PluginHost.ServiceProvider;
        var clipboard = new ImageClipboard();
        using var services = new ServiceCollection().AddSingleton<IClipboardService>(clipboard).BuildServiceProvider();
        try
        {
            PluginHost.ServiceProvider = services;
            var nodes = new DesktopInteractionNodes();
            Assert.ThrowsExactly<InvalidOperationException>(() => nodes.ClipboardImage());
            using var image = new Mat(1, 1, MatType.CV_8UC4, Scalar.All(255));
            clipboard.Image = image;
            Assert.AreSame(image, nodes.ClipboardImage().Source);
            Assert.IsFalse(image.IsDisposed);
            await Assert.ThrowsExactlyAsync<ArgumentException>(() => nodes.CopyFiles([]));
            await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => nodes.CopyFiles(["file.txt"], new CancellationToken(true)));
        }
        finally
        {
            PluginHost.ServiceProvider = original;
        }
    }

    private sealed class ImageClipboard : IClipboardService
    {
        public Mat? Image { get; set; }
        public Mat? GetImage() => Image;
        public bool HasImage() => Image != null;
        public bool HasText() => false;
        public string? GetText() => null;
        public bool SetText(string text) => throw new NotSupportedException();
        public bool HasFiles() => false;
        public IReadOnlyList<string> GetFiles() => [];
        public Task<bool> SetImageAsync(ScreenCaptureResult screenCaptureResult) => throw new NotSupportedException();
    }
}
