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
using KitopiaEx.CustomScenarioMethods;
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

    // Produced by 241f6df with its own PluginCore (ce30283), not by the reader under test.
    [TestMethod]
    public void ReadGraph_190Fixture_RebindsHostMethodAndPreservesLegacyConstraint()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Scenario-1.9.0.json");
        var root = JsonNode.Parse(File.ReadAllBytes(path))!.AsObject();
        var product = ConfigManger.Version;
        try
        {
            ConfigManger.Version = NuGet.Versioning.NuGetVersion.Parse("1.9.1");
            using var graph = CustomScenarioManger.ReadGraph(root);
            var migrated = JsonNode.Parse(ScenarioDependencies.Serialize(graph))!.AsObject();
            Assert.AreEqual("[1.9.0,2.0.0-0)", migrated["LegacyProductVersion"]!.GetValue<string>());
            using var reopened = CustomScenarioManger.ReadGraph(migrated);
            var method = reopened.Nodes.OfType<ScenarioMethodNode>().Single(n =>
                n.ScenarioMethod is { MethodId: "host.search-apps" });
            Assert.IsNotNull(method.ScenarioMethod);
            Assert.IsNotNull(method.ScenarioMethod.Method);
            Assert.AreEqual(nameof(HostScenarioNodes.SearchAppsAsync), method.ScenarioMethod.Method.Name);
            Assert.AreEqual(20, method.Input.Single(p => p.BindingName == "limit").InputObject.Value);
            ConfigManger.Version = NuGet.Versioning.NuGetVersion.Parse("2.0.0");
            Assert.IsTrue(ScenarioDependencies.Inspect(migrated).Issues.Any(i => i.Code == "HOST_INCOMPATIBLE"));
        }
        finally { ConfigManger.Version = product; }
    }

    [TestMethod]
    public void Serialize_LegacyGraph_UsesOneFormatWithoutPinningTheProduct()
    {
        using var graph = ScenarioGraphEditing.Create();
        var root = JsonSerializer.SerializeToNode(graph, ConfigManger.DefaultOptions)!.AsObject();
        root.Remove("Dependencies");
        root.Remove("AutoDependencyNames");
        using var legacy = CustomScenarioManger.ReadGraph(root);
        Assert.IsTrue(legacy.VerifyGraph());
        var wire = JsonNode.Parse(ScenarioDependencies.Serialize(legacy))!.AsObject();
        Assert.AreEqual(3, wire["FormatVersion"]!.GetValue<int>());
        Assert.IsFalse(wire.ContainsKey("RuntimeVersion"));
        Assert.AreEqual("[0.0.0]", wire["Dependencies"]!["Kitopia"]!.GetValue<string>());
        using var loaded = CustomScenarioManger.ReadGraph(wire);
        Assert.IsEmpty(loaded.Dependencies);
        Assert.IsEmpty(legacy.Dependencies);
        Assert.IsFalse(JsonNode.Parse(ScenarioDependencies.Serialize(loaded))!.AsObject().ContainsKey("RuntimeVersion"));
        wire["Dependencies"]!.AsObject().Remove("Kitopia");
        Assert.ThrowsExactly<ScenarioCompatibilityException>(() => CustomScenarioManger.ReadGraph(wire));
    }

    [TestMethod]
    public void ReadGraph_V2ChecksLegacyRuntimeBeforeMigratingToFormatThree()
    {
        using var graph = ScenarioGraphEditing.Create();
        var wire = JsonNode.Parse(ScenarioDependencies.Serialize(graph))!.AsObject();
        wire["FormatVersion"] = 2;
        wire["RuntimeVersion"] = "[1.0.0,1.1.0)";
        wire["LegacyProductVersion"] = "[1.0.0,2.0.0)";
        using var loaded = CustomScenarioManger.ReadGraph(wire);
        Assert.AreEqual("[1.0.0,2.0.0)", loaded.Dependencies["Kitopia"]);
        var migrated = JsonNode.Parse(ScenarioDependencies.Serialize(loaded))!.AsObject();
        using var reopened = CustomScenarioManger.ReadGraph(migrated);
        Assert.AreEqual(loaded.Dependencies["Kitopia"], reopened.Dependencies["Kitopia"]);
        Assert.AreEqual(loaded.CreatedWith, reopened.CreatedWith);
        Assert.AreEqual(3, migrated["FormatVersion"]!.GetValue<int>());
        Assert.IsFalse(migrated.ContainsKey("RuntimeVersion"));
        Assert.AreEqual("[1.0.0,1.1.0)", wire["RuntimeVersion"]!.GetValue<string>());
    }

    [TestMethod]
    [DataRow(4, null, "FORMAT_INCOMPATIBLE")]
    [DataRow(3, null, "FORMAT_INCOMPATIBLE")]
    [DataRow(3, "[1.0.0,)", "FORMAT_INCOMPATIBLE")]
    [DataRow(2, "[9.0.0,)", "RUNTIME_INCOMPATIBLE")]
    [DataRow(2, null, "RUNTIME_INCOMPATIBLE")]
    public void Inspect_UnsupportedContractsBlockRepairBeforeBinding(int format, string? runtime, string code)
    {
        var root = new JsonObject { ["FormatVersion"] = format, ["RuntimeVersion"] = runtime,
            ["Dependencies"] = new JsonObject { ["Kitopia"] = "[0.0.0]", ["missing"] = "1.*" } };
        var error = Assert.ThrowsExactly<ScenarioCompatibilityException>(() => CustomScenarioManger.ReadGraph(root));
        Assert.AreEqual(code, error.Compatibility.Issues[0].Code);
        Assert.IsFalse(error.Compatibility.CanRepair);
    }

    [TestMethod]
    public void Market_UnknownSummary_DoesNotDisplayOrEvaluateFormatZero()
    {
        var release = JsonSerializer.Deserialize<ScenarioRelease>("""
            {"dependencySummary":{"source":"unknown","formatVersion":0,"dependencies":{}}}
            """, JsonSerializerOptions.Web)!;
        Assert.AreEqual(new ScenarioRelease().DependencyStatus, release.DependencyStatus);
        Assert.IsFalse(release.HasRequirements);
        Assert.IsFalse(release.DependencySummary!.Matches);
        Assert.AreEqual(string.Empty, release.DependencySummary.Details);
    }

    [TestMethod]
    public void Market_OnlyV2UsesRuntimeAndUnknownFormatsAreNeverRecommended()
    {
        var releases = JsonSerializer.Deserialize<ScenarioRelease[]>("""
            [
              {"version":"1.2.0","status":1,"canDownload":true,"dependencySummary":{"source":"declared","scenarioNodes":{},"formatVersion":1,"dependencies":{"Kitopia":"[0.0.0,)"}}},
              {"version":"2.0.0","status":1,"canDownload":true,"dependencySummary":{"source":"declared","scenarioNodes":{},"formatVersion":2,"runtimeVersion":"[1.0.0,2.0.0-0)","dependencies":{}}},
              {"version":"3.0.0","status":1,"canDownload":true,"dependencySummary":{"source":"declared","scenarioNodes":{},"formatVersion":2,"runtimeVersion":"[2.0.0,)","dependencies":{}}},
              {"version":"4.0.0","status":1,"canDownload":true,"dependencySummary":{"source":"declared","scenarioNodes":{},"formatVersion":3,"dependencies":{}}},
              {"version":"5.0.0","status":1,"canDownload":true,"dependencySummary":{"source":"declared","scenarioNodes":{},"formatVersion":3,"runtimeVersion":"[1.0.0,)","dependencies":{}}},
              {"version":"6.0.0","status":1,"canDownload":true,"dependencySummary":{"source":"declared","scenarioNodes":{},"formatVersion":4,"dependencies":{}}},
              {"version":"7.0.0","status":1,"canDownload":true,"dependencySummary":{"source":"declared","formatVersion":3,"dependencies":{}}}
            ]
            """, JsonSerializerOptions.Web)!;
        Assert.IsFalse(releases[^1].DependencySummary!.Matches, "Older summaries cannot prove which nodes are required.");
        Assert.AreEqual("2.0.0", ScenarioMarketService.SelectRecommendedRelease(releases[..3])?.Version);
        Assert.AreEqual("4.0.0", ScenarioMarketService.SelectRecommendedRelease(releases)?.Version);
        Assert.IsTrue(releases[0].DependencySummary!.Matches);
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
        CollectionAssert.AreEqual(new[] { "ffmpeg.compress_images" }, result.RequiredNodes!["kitopiaex"]);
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
              {"version":"1.2.0","status":1,"canDownload":true,"dependencySummary":{"source":"declared","scenarioNodes":{},"dependencies":{"Kitopia":"[0.0.0,)"}}},
              {"version":"2.0.0","status":1,"canDownload":true,"dependencySummary":{"source":"declared","scenarioNodes":{},"dependencies":{"Kitopia":"[999.0.0,)"}}},
              {"version":"1.10.0","status":1,"canDownload":true,"dependencySummary":{"source":"declared","scenarioNodes":{},"dependencies":{"Kitopia":"[0.0.0,)"}}},
              {"version":"3.0.0","status":1,"canDownload":true,"dependencySummary":{"source":"inferred","scenarioNodes":{},"dependencies":{"Kitopia":"[0.0.0,)"}}},
              {"version":"4.0.0","status":1,"canDownload":true},
              {"version":"5.0.0","status":3,"canDownload":true,"dependencySummary":{"source":"declared","scenarioNodes":{},"dependencies":{"Kitopia":"[0.0.0,)"}}},
              {"version":"6.0.0","status":1,"canDownload":true,"dependencySummary":{"source":"declared","scenarioNodes":{},"dependencies":{"Kitopia":"[0.0.0,)","missing-plugin":"1.*"}}}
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
              {"version":"1.0.0","status":1,"canDownload":true,"dependencySummary":{"source":"declared","scenarioNodes":{},"dependencies":{"Kitopia":"[0.0.0,)"}}},
              {"version":"1.1.0","status":3,"isArtifactPublished":true,"canDownload":true,"dependencySummary":{"source":"declared","scenarioNodes":{},"dependencies":{"Kitopia":"[0.0.0,)"}}},
              {"version":"1.2.0","status":3,"isArtifactPublished":false,"canDownload":true,"dependencySummary":{"source":"declared","scenarioNodes":{},"dependencies":{"Kitopia":"[0.0.0,)"}}}
            ]
            """, JsonSerializerOptions.Web)!;
        var model = new ScenarioDetailViewModel(new ScenarioMarketItem());
        model.SetReleases(releases);
        var recommended = model.Releases.Single(item => item.IsRecommended);
        Assert.AreEqual("1.1.0", recommended.Version);
        Assert.IsTrue(recommended.IsPendingReview);
    }

    [TestMethod]
    public void Resolve_OnlyExplicitServiceRequirementsRestrictThePluginRange()
    {
        using var graph = ScenarioGraphEditing.Create();
        graph.Nodes.Add(new ScenarioMethodNode
        {
            ScenarioMethod = new ScenarioMethod(ScenarioMethodType.PluginMethod)
            {
                Method = typeof(FfmpegNodes).GetMethod(nameof(FfmpegNodes.CompressImages))!,
                PluginInfo = new PluginLocalInfo { PluginBaseInfo = new PluginBaseInfo
                {
                    NameSign = "kitopiaex", OptionalDependencies = new() { ["kitopiaffmpeg"] = "[1.0.0,2.0.0)" }
                } }
            }
        });
        const string media = "kitopiaffmpeg";
        Assert.AreEqual("[1.0.0,2.0.0)", ScenarioDependencies.Resolve(graph)[media]);
        graph.Dependencies[media] = "1.0.*";
        var range = ScenarioDependencies.Resolve(graph)[media];
        Assert.IsTrue(PluginDependencyService.VersionInRange("1.0.2", range));
        Assert.IsFalse(PluginDependencyService.VersionInRange("1.0.2-beta", range));
        Assert.IsFalse(PluginDependencyService.VersionInRange("1.1.0", range));
        graph.Dependencies[media] = "[2.0.0,)";
        Assert.IsTrue(ScenarioDependencies.Check(graph).Issues.Any(i => i.Name == media && i.Code == "INVALID_DEPENDENCY"));
    }

    [TestMethod]
    public void Resolve_RemovingStricterServiceNode_RelaxesOnlyAutomaticRequirements()
    {
        const string sign = "example.service";
        using var graph = ScenarioGraphEditing.Create();
        var provider = new PluginLocalInfo { PluginBaseInfo = new PluginBaseInfo
        {
            NameSign = "example.provider", OptionalDependencies = new() { [sign] = "[1.0.0,3.0.0)" }
        } };
        ScenarioMethodNode Node(string method) => new()
        {
            ScenarioMethod = new ScenarioMethod(ScenarioMethodType.PluginMethod)
                { PluginInfo = provider, Method = typeof(ServiceFixture).GetMethod(method)! }
        };
        graph.Nodes.Add(Node(nameof(ServiceFixture.Basic)));
        var strict = Node(nameof(ServiceFixture.Strict));
        graph.Nodes.Add(strict);
        var range = ScenarioDependencies.Resolve(graph)[sign];
        Assert.IsFalse(PluginDependencyService.VersionInRange("1.5.0", range));
        Assert.IsTrue(PluginDependencyService.VersionInRange("2.5.0", range));
        Assert.IsFalse(PluginDependencyService.VersionInRange("3.5.0", range));
        graph.Dependencies[sign] = range;
        graph.AutoDependencyNames.Add(sign);
        graph.Nodes.Remove(strict);
        Assert.AreEqual("[1.0.0,3.0.0)", ScenarioDependencies.Resolve(graph)[sign]);
        graph.AutoDependencyNames.Clear();
        Assert.IsFalse(PluginDependencyService.VersionInRange("1.5.0", ScenarioDependencies.Resolve(graph)[sign]));
        ScenarioDependencies.RestoreExplicitRanges(graph, new JsonObject
            { ["ExplicitDependencyRanges"] = new JsonObject { [sign] = "[1.3.0,4.0.0)" } });
        var relaxed = ScenarioDependencies.Resolve(graph)[sign];
        Assert.IsFalse(PluginDependencyService.VersionInRange("1.2.0", relaxed));
        Assert.IsTrue(PluginDependencyService.VersionInRange("1.5.0", relaxed));
        Assert.IsFalse(PluginDependencyService.VersionInRange("3.5.0", relaxed));
    }

    private static class ServiceFixture
    {
        [PluginCore.CustomScenario.Attribute.Scenario.RequiresPlugin("example.service")]
        public static void Basic() { }

        [PluginCore.CustomScenario.Attribute.Scenario.RequiresPlugin("example.service", "[2.0.0,)")]
        public static void Strict() { }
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
        Assert.AreEqual(3, result.GetProperty("formatVersion").GetInt32());
        Assert.IsFalse(result.TryGetProperty("runtimeVersion", out _));
        Assert.IsTrue(result.GetProperty("graphValid").GetBoolean());
        Assert.IsFalse(result.GetProperty("valid").GetBoolean());
        Assert.AreEqual("INVALID_DEPENDENCY", result.GetProperty("dependencyIssues")[0].GetProperty("Code").GetString());
        copy.Dependencies.Remove("probe");
        Assert.Contains("probe", graph.Dependencies.Keys);
    }
}
