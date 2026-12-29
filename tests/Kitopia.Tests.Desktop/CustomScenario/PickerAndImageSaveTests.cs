using System.Reflection;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Features.Services.Plugin;
using Kitopia.Desktop.Features.Utils;
using Kitopia.Desktop.Platform.Windows;
using KitopiaEx.CustomScenarioMethods;
using Microsoft.Extensions.DependencyInjection;
using OpenCvSharp;
using PluginCore;
using PluginCore.CustomScenario;
using PluginCore.CustomScenario.Attribute.Scenario;
using ImageNode = KitopiaEx.CustomScenarioMethods.Image;
using PluginHost = PluginCore.Kitopia;

namespace KitopiaTest.CustomScenario;

[TestClass]
[DoNotParallelize]
public sealed class PickerAndImageSaveTests
{
    [TestMethod]
    [DataRow(typeof(InteractionNodes), nameof(InteractionNodes.PickFile), "interaction.pick-file", "Path", typeof(string))]
    [DataRow(typeof(InteractionNodes), nameof(InteractionNodes.PickFiles), "interaction.pick-files", "Paths", typeof(IReadOnlyList<string>))]
    [DataRow(typeof(InteractionNodes), nameof(InteractionNodes.PickSavePath), "interaction.pick-save-path", "Path", typeof(string))]
    [DataRow(typeof(DesktopInteractionNodes), nameof(DesktopInteractionNodes.PickFolder), "interaction.pick-folder", "Path", typeof(string))]
    public void Picker_ConfirmedFollowsOriginalDataPort(Type owner, string name, string id, string property, Type type)
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var method = owner.GetMethod(name)!;
        var metadata = method.GetCustomAttribute<ScenarioMethodAttribute>()!;
        var plugin = new PluginLocalInfo { PluginBaseInfo = new PluginBaseInfo { NameSign = "kitopiaex" } };
        var node = new ScenarioMethod(method, plugin, metadata, ScenarioMethodType.PluginMethod, services)
            .GenerateNode();
        Assert.IsNotNull(node.ScenarioMethod, name);
        Assert.AreEqual(id, node.ScenarioMethod.MethodId);
        Assert.HasCount(3, node.Output);
        Assert.AreEqual(type, node.Output[1].InputObject.SerializeType);
        Assert.AreEqual(property, node.Output[1].AutoUnboxPropertyName);
        Assert.AreEqual(metadata.GetParameterName("return"), node.Output[1].Title);
        Assert.AreEqual(typeof(bool), node.Output[2].InputObject.SerializeType);
        Assert.AreEqual("Confirmed", node.Output[2].AutoUnboxPropertyName);
        Assert.AreEqual("lang.kitopiaex.dialog.confirmed", node.Output[2].Title);
        Assert.AreEqual("result", ScenarioGraphEditing.Binding(node.Output[1]));
        Assert.AreEqual("confirmed", ScenarioGraphEditing.Binding(node.Output[2]));
    }

    [TestMethod]
    public void Picker_OnlyUsableLocalSelectionsAreConfirmed()
    {
        Assert.IsFalse(new InteractionNodes.PathResult("").Confirmed);
        Assert.IsFalse(new InteractionNodes.PathResult(" ").Confirmed);
        Assert.IsFalse(new InteractionNodes.PathsResult([]).Confirmed);
        Assert.IsTrue(new InteractionNodes.PathResult("image.png").Confirmed);
        Assert.IsTrue(new InteractionNodes.PathsResult(["image.png"]).Confirmed);
    }

    [TestMethod]
    [DataRow(typeof(ScreenCaptureNode), nameof(ScreenCaptureNode.SaveImage))]
    [DataRow(typeof(ImageNode), nameof(ImageNode.Save))]
    public async Task Save_CancelledPickerSkipsDefaultDirectoryAndPreservesManualPath(Type type, string name)
    {
        var previousServices = PluginHost.ServiceProvider;
        var previousConfig = KitopiaEx.Config.INSTANCE;
        var root = Directory.CreateTempSubdirectory();
        using var services = new ServiceCollection().AddSingleton<ScreenCaptureNode>().AddSingleton<IImageTool, ImageTool>()
            .BuildServiceProvider();
        using var image = new Mat(1, 1, MatType.CV_8UC4, Scalar.All(255));
        try
        {
            PluginHost.ServiceProvider = services;
            var directory = Path.Combine(root.FullName, "default");
            KitopiaEx.Config.INSTANCE = new KitopiaEx.Config { ImageSaveDirectory = directory };
            var method = type.GetMethod(name)!;
            var plugin = new PluginLocalInfo { PluginBaseInfo = new PluginBaseInfo { NameSign = "kitopiaex" } };
            var node = new ScenarioMethod(method, plugin, method.GetCustomAttribute<ScenarioMethodAttribute>()!,
                ScenarioMethodType.PluginMethod, services).GenerateNode();
            var values = new ObservableDictionary<string, CustomScenarioValue>();
            node.Input[1].InputObject.Value = new ScreenCaptureResult { Source = image };
            var path = node.Input[2];
            var manual = Path.Combine(root.FullName, "manual.png");
            path.InputObject.Value = manual;
            path.IsConnected = true;
            path.Receive(new InteractionNodes.PathResult("").Path);
            Assert.IsTrue(await node.InvokeAsync(CancellationToken.None, [], values, values, values));
            Assert.AreEqual("", node.Output[1].RuntimeValue);
            Assert.IsFalse(Directory.Exists(directory));
            Assert.IsFalse(File.Exists(manual));

            path.Receive(null);
            Assert.IsTrue(await node.InvokeAsync(CancellationToken.None, [], values, values, values));
            Assert.AreEqual("", node.Output[1].RuntimeValue);
            Assert.IsFalse(Directory.Exists(directory));
            Assert.IsFalse(File.Exists(manual));

            path.IsConnected = false;
            Assert.AreEqual(manual, path.InputObject.Value);
            Assert.IsTrue(await node.InvokeAsync(CancellationToken.None, [], values, values, values));
            Assert.IsTrue(File.Exists(manual));
            path.InputObject.Value = null;
            Assert.IsTrue(await node.InvokeAsync(CancellationToken.None, [], values, values, values));
            Assert.AreEqual(directory, Path.GetDirectoryName((string)node.Output[1].RuntimeValue!));
            Assert.AreEqual(1, Directory.GetFiles(directory).Length);
        }
        finally
        {
            PluginHost.ServiceProvider = previousServices;
            KitopiaEx.Config.INSTANCE = previousConfig;
            root.Delete(true);
        }
    }

    [TestMethod]
    public void Save_ConflictPolicy_PreservesOriginalUnlessExplicitlyOverwrittenAndRevealsFinalPath()
    {
        var previousServices = PluginHost.ServiceProvider;
        var previousSearch = PluginHost.ISearchItemTool;
        var root = Directory.CreateTempSubdirectory();
        using var services = new ServiceCollection().AddSingleton<IImageTool, ImageTool>().BuildServiceProvider();
        using var image = new Mat(1, 1, MatType.CV_8UC4, Scalar.All(255));
        try
        {
            PluginHost.ServiceProvider = services;
            var search = DispatchProxy.Create<ISearchItemTool, RevealProxy>();
            PluginHost.ISearchItemTool = search;
            var capture = new ScreenCaptureResult { Source = image };
            var target = Path.Combine(root.FullName, "photo.png");
            File.WriteAllText(target, "original");
            Assert.Throws<IOException>(() => ImageNode.Save(capture, target, ImageSaveConflict.Fail, openFolder: true));
            Assert.IsNull(((RevealProxy)search).Path);
            Assert.AreEqual(1, root.GetFiles().Length);
            var renamed = ImageNode.Save(capture, target, openFolder: true);
            Assert.AreEqual(Path.Combine(root.FullName, "photo_2.png"), renamed);
            Assert.AreEqual(renamed, ((RevealProxy)search).Path);
            Assert.AreEqual("original", File.ReadAllText(target));
            Assert.AreEqual(target, ImageNode.Save(capture, target, ImageSaveConflict.Overwrite));
            CollectionAssert.AreEqual(File.ReadAllBytes(renamed), File.ReadAllBytes(target));
            Assert.AreEqual(2, root.GetFiles().Length);
            Assert.IsFalse(image.IsDisposed);
        }
        finally
        {
            PluginHost.ServiceProvider = previousServices;
            PluginHost.ISearchItemTool = previousSearch;
            root.Delete(true);
        }
    }

    private class RevealProxy : DispatchProxy
    {
        public string? Path { get; private set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            Assert.AreEqual(nameof(ISearchItemTool.OpenFolder), targetMethod!.Name);
            Path = ((SearchViewItem)args![0]!).OnlyKey;
            return null;
        }
    }
}
