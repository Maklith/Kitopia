using System.Text.Json;
using System.Text.Json.Nodes;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Features.CustomScenario.Services;
using Kitopia.Desktop.Features.CustomScenario.ViewModels;
using Kitopia.Desktop.Features.Mcp;
using Kitopia.Desktop.Features.PluginHost.Services;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Services.Plugin;
using Kitopia.Desktop.Features.Utils;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;

namespace KitopiaTest.CustomScenario;

[TestClass]
[DoNotParallelize]
public sealed class ScenarioDependencyTests
{
    private readonly ServiceProvider _services = new ServiceCollection()
        .AddSingleton<IPluginManger, PluginMangerService>()
        .AddSingleton<IActionRegistry, ActionRegistry>().BuildServiceProvider();
    private IServiceProvider? _previous;

    [TestInitialize]
    public void Initialize()
    {
        _previous = ServiceManager.Services;
        ServiceManager.Services = _services;
    }

    [TestCleanup]
    public void Cleanup()
    {
        ServiceManager.Services = _previous!;
        _services.Dispose();
    }

    [TestMethod]
    public void Serialize_LegacyGraph_AddsHostRangeAndRejectsNextMajorPrerelease()
    {
        using var graph = ScenarioGraphEditing.Create();
        var root = JsonSerializer.SerializeToNode(graph, ConfigManger.DefaultOptions)!.AsObject();
        root.Remove("Dependencies");
        root.Remove("AutoDependencyNames");
        using var legacy = CustomScenarioManger.ReadGraph(root);
        Assert.IsTrue(legacy.VerifyGraph());
        using var loaded = CustomScenarioManger.ReadGraph(JsonNode.Parse(ScenarioDependencies.Serialize(legacy))!.AsObject());
        var range = loaded.Dependencies["Kitopia"];
        Assert.IsTrue(PluginDependencyService.VersionInRange(ConfigManger.Version.ToString(), range));
        Assert.IsFalse(PluginDependencyService.VersionInRange($"{ConfigManger.Version.Major + 1}.0.0-rc.1", range));
        Assert.Contains("Kitopia", loaded.AutoDependencyNames);
        Assert.IsEmpty(legacy.Dependencies);
    }

    [TestMethod]
    public void Inspect_LegacyMethods_ReportsAllPluginsAndNeverDownloadsBundledExtension()
    {
        var root = JsonNode.Parse("""
            {"Nodes":{"$values":[
              {"ScenarioMethod":{"MethodId":"ffmpeg.compress_images","PluginInfo":{"PluginBaseInfo":{"NameSign":"kitopiaex","Version":"99.0.0"}}}},
              {"ScenarioMethod":{"PluginInfo":{"PluginBaseInfo":{"NameSign":"another-probe","Version":"9.0.0"}}}}
            ]}}
            """)!.AsObject();
        var result = ScenarioDependencies.Inspect(root);
        Assert.IsFalse(result.IsCompatible);
        Assert.IsFalse(result.CanRepair);
        Assert.IsTrue(result.Issues.Any(issue => issue.Name == "kitopiaex" && !issue.Repairable));
        Assert.IsTrue(result.Issues.Any(issue => issue.Name == "kitopiaffmpeg" && issue.Repairable));
        Assert.IsTrue(result.Issues.Any(issue => issue.Name == "another-probe" && issue.Repairable));
        Assert.IsTrue(PluginDependencyService.VersionInRange("1.0.0", result.Dependencies["another-probe"]));
    }

    [TestMethod]
    public void Market_OnlyRecommendsNewestPublishedDeclaredMatch_WithoutAnActionableRepair()
    {
        var releases = JsonSerializer.Deserialize<ScenarioRelease[]>("""
            [
              {"version":"1.2.0","status":1,"canDownload":true,"dependencySummary":{"source":"declared","dependencies":{"Kitopia":"[0.0.0,)"}}},
              {"version":"2.0.0","status":1,"canDownload":true,"dependencySummary":{"source":"declared","dependencies":{"Kitopia":"[999.0.0,)"}}},
              {"version":"1.10.0","status":1,"canDownload":true,"dependencySummary":{"source":"declared","dependencies":{"Kitopia":"[0.0.0,)"}}},
              {"version":"3.0.0","status":1,"canDownload":true,"dependencySummary":{"source":"inferred","dependencies":{"Kitopia":"[0.0.0,)"}}},
              {"version":"4.0.0","status":1,"canDownload":true},
              {"version":"5.0.0","status":3,"canDownload":true,"dependencySummary":{"source":"declared","dependencies":{"Kitopia":"[0.0.0,)"}}},
              {"version":"6.0.0","status":1,"canDownload":true,"dependencySummary":{"source":"declared","dependencies":{"Kitopia":"[0.0.0,)","missing-plugin":"1.*"}}}
            ]
            """, JsonSerializerOptions.Web)!;
        var model = new ScenarioDetailViewModel(new ScenarioMarketItem());
        model.SetReleases(releases);
        Assert.AreEqual("1.10.0", model.Releases.Single(item => item.IsRecommended).Version);
        StringAssert.Contains(releases[^1].DependencySummary!.Details, "missing-plugin");
        Assert.IsFalse(model.CanRepairCompatibility);
        model.SetReleases(releases[3..]);
        Assert.IsFalse(model.Releases.Any(item => item.IsRecommended));
    }

    [TestMethod]
    public void Market_PendingNotesDoNotHidePublishedArtifactFromItsAuthor()
    {
        var releases = JsonSerializer.Deserialize<ScenarioRelease[]>("""
            [
              {"version":"1.0.0","status":1,"canDownload":true,"dependencySummary":{"source":"declared","dependencies":{"Kitopia":"[0.0.0,)"}}},
              {"version":"1.1.0","status":3,"isArtifactPublished":true,"canDownload":true,"dependencySummary":{"source":"declared","dependencies":{"Kitopia":"[0.0.0,)"}}},
              {"version":"1.2.0","status":3,"isArtifactPublished":false,"canDownload":true,"dependencySummary":{"source":"declared","dependencies":{"Kitopia":"[0.0.0,)"}}}
            ]
            """, JsonSerializerOptions.Web)!;
        var model = new ScenarioDetailViewModel(new ScenarioMarketItem());
        model.SetReleases(releases);
        var recommended = model.Releases.Single(item => item.IsRecommended);
        Assert.AreEqual("1.1.0", recommended.Version);
        Assert.IsTrue(recommended.IsPendingReview);
    }

    [TestMethod]
    public void Inspect_MediaRepair_RequiresBothRangesAndPreservesFloatingPatterns()
    {
        var root = JsonNode.Parse("""
            {"Dependencies":{"kitopiaffmpeg":"[2.0.0,)"},"Nodes":[
              {"ScenarioMethod":{"MethodId":"ffmpeg.compress_images","PluginInfo":{"PluginBaseInfo":{"NameSign":"kitopiaex"}}}}]}
            """)!.AsObject();
        var conflict = ScenarioDependencies.Inspect(root).Issues.Single(issue => issue.Name == "kitopiaffmpeg");
        Assert.AreEqual("HOST_INCOMPATIBLE", conflict.Code);
        Assert.IsFalse(conflict.Repairable);
        root["Dependencies"]!["kitopiaffmpeg"] = "1.3.*";
        var result = ScenarioDependencies.Inspect(root);
        var media = result.Issues.Single(issue => issue.Name == "kitopiaffmpeg");
        Assert.IsTrue(media.Repairable);
        Assert.IsNotNull(media.AdditionalRange);
        Assert.AreEqual("1.3.2", PluginDependencyService.SelectDependencyVersion(["1.3.2", "1.5.0", "2.0.0"],
            [result.Dependencies[media.Name], media.AdditionalRange]));
    }

    [TestMethod]
    public async Task RunAndPublish_UnsatisfiedDependencies_StopBeforeFirstNodeAndNetwork()
    {
        using var graph = ScenarioGraphEditing.Create();
        graph.Dependencies["Kitopia"] = "[999.0.0,)";
        graph.Dependencies["probe"] = "[2.0.0]";
        var last = graph.LastRun;
        var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => graph.RunAsync());
        StringAssert.Contains(error.Message, "[999.0.0,)");
        StringAssert.Contains(error.Message, "probe");
        Assert.AreEqual(last, graph.LastRun);
        Assert.IsFalse(graph.HasInit);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => ScenarioMarketService.UploadAsync(graph, false));
        Assert.IsFalse(CustomScenarioManger.Save(graph));
        Assert.IsFalse(File.Exists(KitopiaPaths.GetCustomScenarioFilePath(graph.Uuid)));
    }

    [TestMethod]
    public async Task Run_MissingAction_StopsBeforeLastRunChanges()
    {
        using var graph = ScenarioGraphEditing.Create();
        graph.Nodes.Add(new ScenarioMethodNode
        {
            ScenarioMethod = new ScenarioMethod(ScenarioMethodType.Action) { ValueName = "missing/action" }
        });
        var last = graph.LastRun;
        var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => graph.RunAsync());
        StringAssert.Contains(error.Message, "missing/action");
        Assert.AreEqual(last, graph.LastRun);
    }

    [TestMethod]
    public void ImportVerified_IncompatibleAndBrokenGraph_LeaveNoFileOrRegistration()
    {
        using var graph = ScenarioGraphEditing.Create();
        graph.Name = "dependency-import";
        foreach (var invalidGraph in new[] { true, false })
        {
            var root = JsonSerializer.SerializeToNode(graph, ConfigManger.DefaultOptions)!.AsObject();
            if (invalidGraph) root["Nodes"] = new JsonArray();
            else root["Dependencies"] = new JsonObject { ["probe"] = "[2.0.0]", ["second"] = "[3.0.0,)" };
            var id = ScenarioMarketService.PrepareImport(root);
            var error = Assert.ThrowsExactly<ScenarioCompatibilityException>(() =>
                ScenarioMarketService.ImportVerified(root, id, default));
            Assert.AreEqual(!invalidGraph, error.Compatibility.CanRepair);
            Assert.AreEqual(invalidGraph ? 1 : 2, error.Compatibility.Issues.Count);
            Assert.IsFalse(File.Exists(KitopiaPaths.GetCustomScenarioFilePath(id)));
            Assert.IsFalse(CustomScenarioManger.CustomScenarios.Any(item => item.Uuid == id));
        }
    }

    [TestMethod]
    public void Draft_CopyAndDiagnose_RetainsExplicitRangesAndReportsEnvironmentSeparately()
    {
        using var graph = ScenarioGraphEditing.Create();
        graph.Dependencies["probe"] = "not-a-version";
        var draft = new ScenarioDraft(graph);
        using var copy = draft.Graph;
        var result = JsonSerializer.SerializeToElement(draft.Diagnostics(copy, draft.Nodes));
        Assert.IsTrue(result.GetProperty("graphValid").GetBoolean());
        Assert.IsFalse(result.GetProperty("valid").GetBoolean());
        Assert.AreEqual("INVALID_DEPENDENCY", result.GetProperty("dependencyIssues")[0].GetProperty("Code").GetString());
        copy.Dependencies.Remove("probe");
        Assert.Contains("probe", graph.Dependencies.Keys);
    }
}
