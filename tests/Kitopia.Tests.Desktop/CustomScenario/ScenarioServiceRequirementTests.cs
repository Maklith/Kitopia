using System.Reflection;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Features.Services.Plugin;
using KitopiaEx.CustomScenarioMethods;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.CustomScenario.Attribute.Scenario;

namespace KitopiaTest.CustomScenario;

[TestClass]
[DoNotParallelize]
public sealed class ScenarioServiceRequirementTests
{
    [TestMethod]
    [DataRow(typeof(FfmpegNodes))]
    [DataRow(typeof(AdvancedMediaNodes))]
    public void MediaNodes_DeclareOneManifestBackedRequirementPerClass(Type owner)
    {
        var service = owner.GetCustomAttributes<RequiresPluginAttribute>().Single();
        Assert.AreEqual("kitopiaffmpeg", service.NameSign);
        Assert.IsNull(service.VersionRange);
        foreach (var method in owner.GetMethods().Where(method => method.IsDefined(typeof(ScenarioMethodAttribute))))
            Assert.IsFalse(method.IsDefined(typeof(RequiresPluginAttribute)), method.Name);
    }

    [ScenarioMethodAttribute("Service probe")]
    [RequiresPlugin("optional")]
    [RequiresPlugin("required")]
    [RequiresPlugin("narrower", "[1.4.0,3.0.0)")]
    [RequiresPlugin("explicit", "[3.1.0,4.0.0)")]
    private static void Probe() { }

    [TestMethod]
    public void Collect_UsesOwnerManifestAndRetainsExplicitBoundsWithoutWidening()
    {
        var previous = ServiceManager.Services;
        using var services = new ServiceCollection().BuildServiceProvider();
        try
        {
            ServiceManager.Services = services;
            using var graph = ScenarioGraphEditing.Create();
            var plugin = new PluginBaseInfo
            {
                NameSign = "service-probe",
                OptionalDependencies = new() { ["optional"] = "[2.1.0,3.0.0)", ["narrower"] = "[1.0.0,2.0.0)" },
                Dependencies = new() { ["required"] = "[2.2.0,2.3.0)" }
            };
            var method = typeof(ScenarioServiceRequirementTests).GetMethod(nameof(Probe), BindingFlags.Static | BindingFlags.NonPublic)!;
            graph.Nodes.Add(new ScenarioMethod(method, new PluginLocalInfo { PluginBaseInfo = plugin },
                method.GetCustomAttribute<ScenarioMethodAttribute>()!, ScenarioMethodType.PluginMethod, services).GenerateNode());

            var ranges = ScenarioDependencies.Collect(graph);
            var report = new ScenarioDependencyReport(ScenarioDependencies.CheckForDisplay(graph));
            var service = report.Groups.Single(group => group.Provider == "narrower");
            StringAssert.Contains(service.Summary, "Service probe");
            StringAssert.Contains(service.Details, "≥1.4.0");
            StringAssert.Contains(service.Details, "< 2.0.0");
            Assert.IsFalse(report.Details.Contains(ScenarioDependencies.AnyVersion));
            Assert.AreEqual("[2.1.0,3.0.0)", ranges["optional"]);
            Assert.AreEqual("[2.2.0,2.3.0)", ranges["required"]);
            Assert.AreEqual("[3.1.0,4.0.0)", ranges["explicit"]);
            Assert.IsFalse(PluginDependencyService.VersionInRange("1.3.0", ranges["narrower"]));
            Assert.IsTrue(PluginDependencyService.VersionInRange("1.4.0", ranges["narrower"]));
            Assert.IsFalse(PluginDependencyService.VersionInRange("2.0.0", ranges["narrower"]));
        }
        finally { ServiceManager.Services = previous; }
    }
}
