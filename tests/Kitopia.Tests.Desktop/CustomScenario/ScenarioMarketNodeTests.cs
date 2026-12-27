using System.Text.Json;
using Kitopia.Desktop.Features.CustomScenario.Services;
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
    }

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
