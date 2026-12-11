using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Kitopia.Desktop.Features.CustomScenario.Services;
using Kitopia.Desktop.Features.PluginHost;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.Services.Plugin;
using Kitopia.Desktop.Features.ViewModel.Main;
using Kitopia.Desktop.Startup;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;

namespace KitopiaTest.Services;

[TestClass]
[DoNotParallelize]
public sealed class DesktopDependencyInjectionTests
{
    private sealed class RecordingContextMenuConfiger : IExplorerContextMenuConfiger
    {
        public List<ContextMenuItem> LastItems { get; } = [];

        public bool OverwriteMenuItems(List<ContextMenuItem> contextMenuItems)
        {
            LastItems.Clear();
            LastItems.AddRange(contextMenuItems);
            return true;
        }

        public bool AddMenuItem(ContextMenuItem contextMenuItem) => true;

        public bool RemoveMenuItem(string title) => true;

        public bool RemoveMenuItem(ContextMenuItem contextMenuItem) => true;

        public List<ContextMenuItem> GetAllMenuItems() => LastItems;
    }

    private sealed class FakeAction(string id, ActionSurface surfaces) : IAction
    {
        public ActionDefinition Definition { get; } = new()
        {
            Id = id,
            Name = id,
            Description = id,
            Category = "Test",
            IconSymbol = 0xe000,
            Order = 1,
            Surfaces = surfaces
        };

        public ValueTask ExecuteAsync(ActionContext context, CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;
    }

    [TestMethod]
    public void DesktopServiceRegistrations_ResolveRefactoredServices_WithoutGlobalServiceManager()
    {
        var originalServices = ServiceManager.Services;
        ServiceManager.Services = null!;
        try
        {
            using var services = new ServiceCollection()
                .AddDesktopCoreServices()
                .AddDesktopSearchAndAiServices()
                .AddDesktopDeviceCommunication()
                .AddDesktopUiAndScenarios()
                .AddDesktopPlatformServices()
                .BuildServiceProvider();

            Assert.IsNotNull(services.GetRequiredService<IActionRegistry>());
            Assert.IsNotNull(services.GetRequiredService<INavigationService>());
            Assert.IsNotNull(services.GetRequiredService<ITaskEditorOpenService>());
            Assert.IsNotNull(services.GetRequiredService<ISearchItemChooseService>());
            Assert.IsNotNull(services.GetRequiredService<ISearchWindowService>());
            Assert.IsNotNull(services.GetRequiredService<IMouseQuickWindowService>());
            Assert.IsNotNull(services.GetRequiredService<IScreenCaptureWindow>());
            Assert.IsNotNull(services.GetRequiredService<IScenarioUploadService>());
            var mainViewModel = services.GetRequiredService<MainWindowViewModel>();
            Assert.IsNotNull(mainViewModel);
            var scenarioMenuItem = mainViewModel.MenuItems.Single(item => item.Key == "scenario");
            scenarioMenuItem.ActivateCommand.Execute(null);
            Assert.IsTrue(scenarioMenuItem.IsSelected);
            Assert.AreEqual("scenario", services.GetRequiredService<INavigationService>().CurrentPageRoute);
        }
        finally
        {
            ServiceManager.Services = originalServices;
        }
    }

    [TestMethod]
    public void InitializeContextMenu_WithInjectedDependencies_DoesNotRequireServiceManager()
    {
        var originalServices = ServiceManager.Services;
        ServiceManager.Services = null!;
        try
        {
            using var provider = new ServiceCollection().BuildServiceProvider();
            var registry = new ActionRegistry(provider);
            using var registration = registry.Register(new FakeAction("test/explorer", ActionSurface.Explorer));
            var configer = new RecordingContextMenuConfiger();

            PluginOverall.InitializeContextMenu(registry, configer);

            Assert.AreEqual(1, configer.LastItems.Count);
            StringAssert.Contains(configer.LastItems[0].Arguments, "test/explorer");
        }
        finally
        {
            ServiceManager.Services = originalServices;
        }
    }

    [TestMethod]
    public void AssemblyLoadContextH_UsesInjectedDependencyContextResolver()
    {
        var fixturePath = Path.Combine(AppContext.BaseDirectory, "PluginFixture", "PluginUnload.dll");
        Assert.IsTrue(File.Exists(fixturePath), $"Missing fixture assembly at {fixturePath}");

        var resolvedKeys = new List<string>();
        var dependencyContext = new AssemblyLoadContextH(fixturePath, "dep-ctx-test", new Dictionary<string, string>());
        var consumerContext = new AssemblyLoadContextH(
            fixturePath,
            "consumer-ctx-test",
            new Dictionary<string, string> { ["dep-plugin"] = "1.0.0" },
            key =>
            {
                resolvedKeys.Add(key);
                return key == "dep-plugin" ? dependencyContext : null;
            });

        try
        {
            var depAssemblyName = dependencyContext.Assembly.GetName().Name!;
            var loadMethod = typeof(AssemblyLoadContextH).GetMethod("Load", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var resolved = (Assembly?)loadMethod.Invoke(consumerContext, [new AssemblyName(depAssemblyName)]);

            Assert.AreSame(dependencyContext.Assembly, resolved);
            CollectionAssert.Contains(resolvedKeys, "dep-plugin");
        }
        finally
        {
            dependencyContext.Unload();
            consumerContext.Unload();
        }
    }
}
