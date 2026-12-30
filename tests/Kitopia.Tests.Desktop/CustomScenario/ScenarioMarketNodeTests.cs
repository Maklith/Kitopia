using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Kitopia.Desktop.Features.CustomScenario.Views;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Features.CustomScenario.Services;
using Kitopia.Desktop.Features.CustomScenario.ViewModels;
using Kitopia.Feature.Localization;
using Kitopia.Desktop.Features.Services.Plugin;
using JsonConvert = Newtonsoft.Json.JsonConvert;

namespace KitopiaTest.CustomScenario;

[TestClass]
[DoNotParallelize]
public sealed class ScenarioMarketNodeTests
{
    [TestMethod]
    public void SelectRecommendedRelease_RequiresEveryHostMethodAndSkipsUnavailableVersions()
    {
        var releases = JsonSerializer.Deserialize<ScenarioRelease[]>("""
            [
              {"version":"1.0.0","status":1,"canDownload":true,"dependencySummary":{"source":"declared","formatVersion":3,"dependencies":{},"scenarioNodes":{}}},
              {"version":"1.1.0","status":1,"canDownload":true,"dependencySummary":{"source":"declared","formatVersion":3,"dependencies":{},"scenarioNodes":{"Kitopia":["host.search-apps","device.online"]}}},
              {"version":"1.2.0","status":1,"canDownload":true,"dependencySummary":{"source":"declared","formatVersion":3,"dependencies":{},"scenarioNodes":{"Kitopia":["host.search-apps","device.future"]}}},
              {"version":"1.3.0","status":1,"canDownload":true,"dependencySummary":{"source":"declared","formatVersion":3,"dependencies":{}}},
              {"version":"1.4.0","status":1,"canDownload":false,"dependencySummary":{"source":"declared","formatVersion":3,"dependencies":{},"scenarioNodes":{}}}
            ]
            """, JsonSerializerOptions.Web)!;

        Assert.AreSame(releases[1], ScenarioMarketService.SelectRecommendedRelease(releases));
        Assert.IsNull(ScenarioMarketService.SelectRecommendedRelease(releases[2..]));
        StringAssert.Contains(releases[2].DependencySummary!.Details, "device.future");
        Assert.AreNotEqual(releases[1].DependencyStatus, releases[2].DependencyStatus);
        var match = releases[1].DependencySummary!.Report!;
        Assert.AreEqual(Lang.Get("lang.kitopia.scenarios.satisfied"), match.Status);
        Assert.AreNotEqual(Lang.Get("lang.kitopia.requirements.met"), match.Status);
        Assert.AreEqual(Lang.Get("lang.kitopia.requirements.builtin"), match.Groups.Single().Status);
        Assert.AreEqual(Lang.Get("lang.kitopia.requirements.missing_nodes"),
            releases[2].DependencySummary!.Report!.Groups.Single().Status);
        Assert.AreEqual(new ScenarioRelease().DependencyStatus, releases[3].DependencyStatus);
    }

    [TestMethod]
    [DataRow("null")]
    [DataRow("{\"Kitopia\":[]}")]
    [DataRow("{\"Kitopia\":[null]}")]
    [DataRow("{\"Kitopia\":[\"  \"]}")]
    [DataRow("{\"undeclared\":[\"host.search-apps\"]}")]
    public void Summary_IncompleteCatalogNeverClaimsAMatch(string catalog)
    {
        var summary = JsonSerializer.Deserialize<ScenarioDependencySummary>($$"""
            {"source":"declared","formatVersion":3,"dependencies":{},"scenarioNodes":{{catalog}}}
            """, JsonSerializerOptions.Web)!;
        Assert.IsFalse(summary.Matches);
        Assert.AreEqual(new ScenarioRelease().DependencyStatus, summary.StatusText);
        Assert.AreEqual(Lang.Get("lang.kitopia.scenarios.node_catalog_unknown"), summary.Report!.Status);
        Assert.IsEmpty(summary.Report.Groups);
    }

    [TestMethod]
    [DataRow("[0.0.0-0,)", null)]
    [DataRow("[1.0.0,1.1.0)", "≥1.0.0, < 1.1.0")]
    public void LegacyRuntime_ShowsOnlyRealConstraintsInSummaryAndPreflight(string runtime, string? expected)
    {
        var summary = new ScenarioDependencySummary
        {
            Source = "declared", FormatVersion = 2, RuntimeVersion = runtime, Dependencies = [], ScenarioNodes = []
        };
        var root = System.Text.Json.Nodes.JsonNode.Parse("""
            {"FormatVersion":2,"Dependencies":{"Kitopia":"[0.0.0]"}}
            """)!.AsObject();
        root["RuntimeVersion"] = runtime;
        var preflight = ScenarioDependencies.Inspect(root);
        Assert.IsTrue(summary.Matches);
        Assert.IsTrue(preflight.IsCompatible);
        Assert.AreEqual(runtime, preflight.Runtime);
        var technical = Lang.Format("lang.kitopia.scenarios.format_version", "v2");
        if (expected != null) technical += Environment.NewLine + Lang.Format("lang.kitopia.scenarios.runtime_version", expected);
        Assert.AreEqual(technical, summary.Report!.Technical);
        Assert.AreEqual(technical, new ScenarioDependencyReport(preflight).Technical);
    }

    [TestMethod]
    public void VerifiedPreflight_PreservesNodeAndRepairEvidenceWithoutExposingWireMetadata()
    {
        var root = System.Text.Json.Nodes.JsonNode.Parse("""
            {"FormatVersion":3,"CreatedWith":{"ProductVersion":"9.8.7","SdkVersion":"8.7.6"},
             "Dependencies":{"Kitopia":"[0.0.0]","fixture-missing":"[0.0.0-0,)"},
             "Nodes":[{"ScenarioMethod":{"MethodId":"read.fixture","PluginInfo":{"PluginBaseInfo":{"NameSign":"fixture-missing"}}}}]}
            """)!.AsObject();
        var failure = Assert.ThrowsExactly<ScenarioCompatibilityException>(() => CustomScenarioManger.ReadGraph(root));
        var view = new ScenarioDetailViewModel(new ScenarioMarketItem()) { Compatibility = failure.Compatibility };
        var report = view.CompatibilityReport!;
        Assert.IsTrue(view.CanRepairCompatibility);
        Assert.AreEqual("fixture-missing", report.Groups.Single().Provider);
        StringAssert.Contains(report.Groups.Single().Details, "read.fixture");
        StringAssert.Contains(report.Technical!, "9.8.7");
        StringAssert.Contains(report.Technical!, "8.7.6");
        Assert.IsFalse(report.Details.Contains("[0.0.0"));
        Assert.IsFalse(report.Groups.Single().Details.Contains("9.8.7"));
        Assert.IsFalse(failure.Message.Contains(ScenarioDependencies.AnyVersion));
        Assert.AreEqual(ScenarioDependencies.AnyVersion, failure.Compatibility.Dependencies["fixture-missing"]);
        Assert.IsFalse(view.CanImportOffline);
    }

    [TestMethod]
    public Task Detail_ExpandsCatalogSeparatelyFromVerifiedPreflight() => HeadlessTest.RunAsync(() =>
    {
        var model = new ScenarioDetailViewModel(new ScenarioMarketItem());
        var release = new ScenarioRelease
        {
            Version = "1.0.0", Status = 1, CanDownload = true,
            DependencySummary = new ScenarioDependencySummary
            {
                Source = "declared", FormatVersion = 3, Dependencies = [],
                ScenarioNodes = new() { ["Kitopia"] = ["device.online"] }
            }
        };
        model.SetReleases([release]);
        var detail = new ScenarioDetail { DataContext = model };
        var window = new Window { Content = detail, Width = 900, Height = 720 };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var catalog = detail.GetVisualDescendants().OfType<Expander>()
                .Single(e => e.DataContext == release && e.IsVisible && Equals(e.Header, release.DependencyStatus));
            catalog.IsExpanded = true;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var panel = catalog.GetVisualDescendants().OfType<ScenarioDependencyPanel>().Single();
            var report = (ScenarioDependencyReport)panel.DataContext!;
            Assert.AreEqual(release.DependencyStatus, report.Status);
            StringAssert.Contains(report.Groups.Single().Details, "device.online");
            Assert.IsFalse(panel.GetVisualDescendants().OfType<Expander>().First().IsExpanded);
            Assert.IsFalse(model.CanRepairCompatibility);
            model.Compatibility = new ScenarioCompatibility(new Dictionary<string, string>(),
                [new("INVALID_GRAPH", "scenario", "port mismatch")]);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var preflight = detail.GetVisualDescendants().OfType<ScenarioDependencyPanel>().Single(view => view != panel);
            Assert.AreEqual("port mismatch", ((ScenarioDependencyReport)preflight.DataContext!).Problems);
            Assert.AreSame(report, panel.DataContext);
            Assert.IsFalse(model.CanRepairCompatibility);
        }
        finally { window.Close(); }
        return Task.FromResult(true);
    });

    [TestMethod]
    public void PluginCatalog_WirePreservesAliasesAndUnknownPerPlatform()
    {
        var version = JsonConvert.DeserializeObject<VersionDetail>("""
            {"compatibilityByPlatform":{
                "win-arm64":{"source":"declared","scenarioNodes":["Stable.Id","former.id"]},
                "win-x64":{"source":"declared","scenarioNodes":[]},
                "linux-x64":{"source":"legacy"}
            }}
            """)!;
        CollectionAssert.AreEqual(new[] { "Stable.Id", "former.id" }, version.GetCompatibility("win-arm64")!.ScenarioNodes);
        Assert.IsEmpty(version.GetCompatibility("win-x64")!.ScenarioNodes!);
        Assert.IsNull(version.GetCompatibility("linux-x64")!.ScenarioNodes);
    }
}
