using System.Text.Json;
using System.Xml.Linq;
using NuGet.Versioning;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Services.Plugin;
using PluginCore;
using PluginCore.Config;

namespace KitopiaTest.Architecture;

[TestClass]
public sealed class PluginHostRuntimeTests
{
    [TestMethod]
    public void RemovalConfirmation_ChangedClosureVersionDirectoryOrInstance_RequiresNewConsent()
    {
        static PluginLocalInfo Local(string name) => new()
        {
            PluginBaseInfo = new PluginBaseInfo { NameSign = name, Version = "1.0.0", Dependencies = [] },
            Path = name, FullPath = Path.Combine(name, "entry.dll")
        };
        var root = Local("root");
        var dependent = Local("dependent");
        var approved = new HashSet<PluginManager.RemovalTarget> { new(root), new(dependent) };
        Assert.IsTrue(PluginManager.MatchesRemoval(approved, [dependent, root]));
        Assert.IsFalse(PluginManager.MatchesRemoval(approved, [root, dependent, Local("new-dependent")]));
        Assert.IsFalse(PluginManager.MatchesRemoval(approved, [root]));
        Assert.IsFalse(PluginManager.MatchesRemoval(approved, [root, Local("dependent")]));
        root.PluginBaseInfo = root.PluginBaseInfo with { Version = "2.0.0" };
        Assert.IsFalse(PluginManager.MatchesRemoval(approved, [root, dependent]));
        root.PluginBaseInfo = root.PluginBaseInfo with { Version = "1.0.0" };
        dependent.Path = "elsewhere";
        Assert.IsFalse(PluginManager.MatchesRemoval(approved, [root, dependent]));
        var bundled = Local("kitopiaex");
        approved = [new(root), new(bundled)];
        Assert.IsFalse(PluginManager.MatchesRemoval(approved, [root, bundled]));
    }

    [TestMethod]
    [DataRow("1.2.0", "1.0.0", true)]
    [DataRow("2.0.0", "1.0.0", true)]
    [DataRow("0.9.0", "1.0.0", false)]
    [DataRow("1.0.0", "[1.0]", true)]
    [DataRow("1.0.0+build.2", "[1.0.0+build.1]", true)]
    [DataRow("1.0.0.1", "[1.0.0]", false)]
    [DataRow("1.0.1", "[1.0.0]", false)]
    [DataRow("1.0.0", "[1.0.0,2.0.0)", true)]
    [DataRow("2.0.0", "[1.0.0,2.0.0)", false)]
    [DataRow("1.0.0", "(1.0.0,2.0.0]", false)]
    [DataRow("2.0.0", "(1.0.0,2.0.0]", true)]
    [DataRow("0.9.0", "(,1.0.0)", true)]
    [DataRow("1.0.0", "(,1.0.0)", false)]
    [DataRow("2.0.0", "[1.0.0,)", true)]
    [DataRow("1.2.5", "1.2.*", true)]
    [DataRow("1.3.0", "1.2.*", false)]
    [DataRow("1.2.5-beta.1", "1.2.*", false)]
    [DataRow("1.2.5-beta.1", "1.2.*-*", true)]
    [DataRow("1.3.0-beta.1", "1.2.*-*", false)]
    [DataRow("1.2.3-rc.2", "1.2.3-rc.*", true)]
    [DataRow("1.2.3-beta.2", "1.2.3-rc.*", false)]
    [DataRow("1.0.0-beta.2", "[1.0.0-beta.2]", true)]
    [DataRow("1.0.0-BETA.2", "[1.0.0-beta.2]", true)]
    [DataRow("1.5.0-beta.2", "[1.0.0,2.0.0)", true)]
    [DataRow("1.7.0-rc.1", "[1.5.0,2.0.0)", true)]
    [DataRow("1.7.0-rc.1", "[1.7.0,2.0.0)", false)]
    [DataRow("1.5.0-beta.2", "[1.0.0-beta.1,2.0.0)", true)]
    [DataRow("1.5.0-beta.2", "(,2.0.0-beta.1)", true)]
    [DataRow("0.3.5.1", "*", true)]
    [DataRow("2.0.0", " * ", true)]
    [DataRow("1.0.0-beta.1", "*", false)]
    [DataRow("1.0.0-beta.1", "*-*", true)]
    [DataRow("invalid", "*", false)]
    [DataRow("1.0.0", "", false)]
    [DataRow("1.0.0", "^1.0.0", false)]
    [DataRow("1.0.0", "1.0.0 - 2.0.0", false)]
    [DataRow("1.0.0", ">=1.0.0", false)]
    public void VersionInRange_NuGetSemVerRanges_UseIntervalBounds(string version, string range, bool expected)
        => Assert.AreEqual(expected, PluginDependencyService.VersionInRange(version, range));

    [TestMethod]
    [DataRow("1.0.0", "1.2.0")]
    [DataRow("[1.0.0,2.0.0)", "1.2.0")]
    [DataRow("[1.2.5]", "1.2.5")]
    [DataRow("1.2.*", "1.2.5")]
    [DataRow("1.*", "1.5.0")]
    [DataRow("*", "2.0.0")]
    [DataRow("*-*", "3.0.0-beta.1")]
    [DataRow("1.2.*-*", "1.2.6-rc.1")]
    [DataRow("[1.2.6-rc.1,2.0.0)", "1.2.6-rc.1")]
    [DataRow("[1.9.0]", null)]
    [DataRow("4.*", null)]
    [DataRow("^1.0.0", null)]
    public void SelectDependencyVersion_UsesLowestOrFloatingHighestMatch(string range, string? expected)
    {
        string[] versions = ["1.5.0", "invalid", "3.0.0-beta.1", "1.2.5", "2.0.0", "1.2.6-rc.1", "1.2.0"];

        Assert.AreEqual(expected, PluginDependencyService.SelectDependencyVersion(versions, range));
        Assert.AreEqual(expected, PluginDependencyService.SelectDependencyVersion(versions.Reverse(), range));
    }

    [TestMethod]
    public void SelectDependencyVersion_SharedDependency_SatisfiesEveryRange()
    {
        string[] versions = ["1.1.0", "1.5.0", "2.0.0"];

        Assert.AreEqual("1.5.0", PluginDependencyService.SelectDependencyVersion(
            versions, ["[1.0.0,2.0.0)", "[1.5.0,3.0.0)"]));
        Assert.IsNull(PluginDependencyService.SelectDependencyVersion(
            versions, ["[1.0.0,1.5.0)", "[1.5.0,3.0.0)"]));
    }

    [TestMethod]
    [DoNotParallelize]
    [DataRow("0.3.5.1", "*", true)]
    [DataRow("0.3.5.1", "[0.3.0,0.4.0)", true)]
    [DataRow("0.3.5.1", "[0.3.5.1]", true)]
    [DataRow("0.3.5.1", "0.3.0", true)]
    [DataRow("0.3.5.1", "[0.2.0,0.3.0)", false)]
    [DataRow("0.3.5.1", "[0.3.5.0]", false)]
    [DataRow("0.3.5.1", "1.0.0", false)]
    [DataRow("0.3.5.1", "invalid", false)]
    [DataRow("1.0.0-beta.1", "*", false)]
    [DataRow("1.0.0-beta.1", "*-*", true)]
    [DataRow("1.0.0-beta.1", "[1.0.0-beta.1]", true)]
    [DataRow("1.0.0-beta.1", "[1.0.0-beta.2,2.0.0)", false)]
    [DataRow("1.5.0-beta.2", "[1.0.0,2.0.0)", true)]
    [DataRow("1.7.0-rc.1", "[1.5.0,2.0.0)", true)]
    [DataRow("1.7.0-rc.1", "[1.7.0,2.0.0)", false)]
    [DataRow("1.0.0-beta.1+build.2", "[1.0.0-beta.1+build.1]", true)]
    public void CheckDependencies_HostVersion_UsesCompatibilityBounds(string version, string range, bool expected)
    {
        var previousVersion = ConfigManger.Version;
        ConfigManger.Version = NuGetVersion.Parse(version);
        try
        {
            var info = new PluginLocalInfo
            {
                PluginBaseInfo = new PluginBaseInfo
                {
                    Name = "Test plugin",
                    NameSign = "test",
                    Version = "1.0.0",
                    Dependencies = new Dictionary<string, string> { ["Kitopia"] = range }
                }
            };
            var (canLoad, results) = PluginDependencyService.CheckDependencies([], info.PluginBaseInfo.Dependencies, []);
            Assert.AreEqual(expected, canLoad);
            if (expected)
            {
                Assert.IsEmpty(results);
                PluginManager.ValidateDependencies(info, [], []);
            }
            else
            {
                Assert.AreEqual(PluginDependencyService.VersionCheckResult.Kitopia版本不匹配, results["Kitopia"]);
                var exception = Assert.ThrowsExactly<InvalidOperationException>(() =>
                    PluginManager.ValidateDependencies(info, [], []));
                StringAssert.Contains(exception.Message, $"当前 {version}");
                StringAssert.Contains(exception.Message, $"要求 {range}");
            }
        }
        finally
        {
            ConfigManger.Version = previousVersion;
        }
    }

    [TestMethod]
    public void CheckDependencies_EnabledPrereleaseDependencyWithinRange_CanLoad()
    {
        var available = new PluginBaseInfo
        {
            Name = "Dependency",
            NameSign = "dependency",
            Version = "1.7.0-rc.1",
            Dependencies = new Dictionary<string, string>()
        };

        var (canLoad, results) = PluginDependencyService.CheckDependencies(
            [available], new Dictionary<string, string> { ["dependency"] = "[1.5.0,2.0.0)" }, ["dependency"]);

        Assert.IsTrue(canLoad);
        Assert.IsEmpty(results);
    }

    [TestMethod]
    public void CheckDependencies_InstalledOutsideFloatingRange_ReportsMismatch()
    {
        var available = new PluginBaseInfo
        {
            Name = "Dependency",
            NameSign = "dependency",
            Version = "0.3.5.1",
            Dependencies = new()
        };
        var (canLoad, results) = PluginDependencyService.CheckDependencies(
            [available], new Dictionary<string, string> { ["dependency"] = "0.2.*" }, ["dependency"]);

        Assert.IsFalse(canLoad);
        Assert.AreEqual(PluginDependencyService.VersionCheckResult.依赖版本不匹配, results["dependency"]);
    }

    [TestMethod]
    public void CheckDependencies_EnabledCompatibleDependency_CanLoad()
    {
        var available = new PluginBaseInfo
        {
            Name = "Dependency",
            NameSign = "dependency",
            Version = "1.2.0",
            Dependencies = new Dictionary<string, string>()
        };

        var (canLoad, results) = PluginDependencyService.CheckDependencies(
            [available],
            new Dictionary<string, string> { ["dependency"] = "[1.0.0,2.0.0)" },
            ["dependency"]);

        Assert.IsTrue(canLoad);
        Assert.AreEqual(0, results.Count);
    }

    [TestMethod]
    public void CheckDependencies_InstalledButDisabledDependency_ReportsDisabled()
    {
        var available = new PluginBaseInfo
        {
            Name = "Dependency",
            NameSign = "dependency",
            Version = "1.2.0",
            Dependencies = new Dictionary<string, string>()
        };

        var (canLoad, results) = PluginDependencyService.CheckDependencies(
            [available],
            new Dictionary<string, string> { ["dependency"] = "[1.0.0,2.0.0)" },
            []);

        Assert.IsFalse(canLoad);
        Assert.AreEqual(
            PluginDependencyService.VersionCheckResult.依赖未启用,
            results["dependency"]);
    }

    [TestMethod]
    public void PluginInfoUiHelper_WebCardPresentationProperties_FormatExpectedValues()
    {
        var helper = new PluginInfoUiHelper
        {
            PluginBaseInfo = new PluginBaseInfo
            {
                Name = "天气小组件",
                NameSign = "weather_show",
                Version = "1.0.0",
                Description = "一个桌面小组件用于显示天气"
            },
            OnlinePluginInfo = new OnlinePluginInfo
            {
                Name = "天气小组件",
                NameSign = "weather_show",
                LastVersion = "1.0.0",
                AuthorNickname = "Maklith",
                PublicationStatus = 2,
                AvailablePlatforms = ["windows"],
                DownloadCounts = 6,
                Updatetime = new DateTime(2026, 8, 28)
            },
            IsLocal = false,
            AuthorName = "Maklith"
        };

        Assert.AreEqual("天", helper.PluginInitial);
        Assert.AreEqual("M", helper.AuthorInitial);
        Assert.IsFalse(string.IsNullOrWhiteSpace(helper.PublicationStatusText));
        Assert.IsFalse(string.IsNullOrWhiteSpace(helper.VersionAndDateText));
        Assert.IsFalse(string.IsNullOrWhiteSpace(helper.DownloadCountText));
        CollectionAssert.AreEqual(new[] { "Windows x64" }, (System.Collections.ICollection)helper.DisplayPlatforms);
    }

    [TestMethod]
    public void MarketPageViewModel_PaginationAndPlatformOptions_InitializeCorrectly()
    {
        var vm = new Kitopia.Desktop.Features.ViewModel.Pages.MarketPageViewModel();
        var currentRid = PluginNetworkService.GetCurrentRuntimeIdentifier();
        Assert.AreEqual(11, vm.PlatformOptions.Count);
        Assert.IsFalse(string.IsNullOrWhiteSpace(vm.PlatformOptions[0].Label));
        Assert.AreEqual("", vm.PlatformOptions[0].Value);
        Assert.IsFalse(string.IsNullOrWhiteSpace(vm.PlatformOptions[1].Label));
        StringAssert.Contains(vm.PlatformOptions[1].Label, PluginInfoUiHelper.FormatPlatformName(currentRid));
        Assert.AreEqual(currentRid, vm.PlatformOptions[1].Value);
        Assert.AreEqual("windows", vm.PlatformOptions[2].Value);
        Assert.AreEqual("osx", vm.PlatformOptions[3].Value);
        Assert.AreEqual("linux", vm.PlatformOptions[4].Value);
        Assert.AreEqual("win-x64", vm.PlatformOptions[5].Value);
        Assert.AreEqual("linux-arm64", vm.PlatformOptions[10].Value);

        Assert.AreEqual(1, vm.CurrentPage);
        Assert.IsFalse(vm.CanPreviousPage);
        Assert.AreEqual("1 / 1", vm.PageDisplayText);

        // Test jump to page logic
        vm.TotalPages = 5;
        Assert.IsTrue(vm.CanNextPage);
        Assert.IsTrue(vm.HasMultiplePages);

        vm.TargetPageText = "3";
        vm.JumpToPageCommand.Execute(null);
        Assert.AreEqual(3, vm.CurrentPage);
        Assert.IsTrue(vm.CanPreviousPage);
        Assert.IsTrue(vm.CanNextPage);
        Assert.AreEqual("3 / 5", vm.PageDisplayText);

        vm.NextPageCommand.Execute(null);
        Assert.AreEqual(4, vm.CurrentPage);

        vm.PreviousPageCommand.Execute(null);
        Assert.AreEqual(3, vm.CurrentPage);

        // Test search by author
        var pluginItem = new Kitopia.Desktop.Features.Services.Plugin.PluginInfoUiHelper
        {
            PluginBaseInfo = new PluginCore.PluginBaseInfo { Name = "Test", NameSign = "test_plugin" },
            OnlinePluginInfo = new Kitopia.Desktop.Features.Services.Plugin.OnlinePluginInfo
            {
                AuthorUserName = "Maklith",
                AuthorNickname = "马克里斯"
            },
            IsLocal = false,
            AuthorName = "马克里斯"
        };
        vm.SearchAuthorCommand.Execute(pluginItem);
        Assert.AreEqual("@Maklith", vm.Keyword);
        Assert.AreEqual(1, vm.CurrentPage);
    }

    [TestMethod]
    [DoNotParallelize]
    public void PluginNetworkService_CreateAuthorizedGetRequest_AttachesBearerTokenWhenPresent()
    {
        var originalConfigs = Kitopia.Desktop.Features.Services.Config.ConfigManger.Configs;
        try
        {
            var config = new Kitopia.Desktop.Features.Services.Config.KitopiaConfig();
            Kitopia.Desktop.Features.Services.Config.ConfigManger.Configs = new Dictionary<string, ConfigBase>
            {
                ["KitopiaConfig"] = config
            };

            config.userToken = "stale-persisted-token";
            var account = new KitopiaTest.Services.AccountServiceTests.FakeAccountService();
            using var anonymousReq = PluginNetworkService.CreateAuthorizedGetRequest("all", account);
            Assert.IsNull(anonymousReq.Headers.Authorization);

            account.CurrentToken = "test_desktop_token_12345";
            using var authReq = PluginNetworkService.CreateAuthorizedGetRequest("all", account);
            Assert.IsNotNull(authReq.Headers.Authorization);
            Assert.AreEqual("Bearer", authReq.Headers.Authorization.Scheme);
            Assert.AreEqual("test_desktop_token_12345", authReq.Headers.Authorization.Parameter);
        }
        finally
        {
            Kitopia.Desktop.Features.Services.Config.ConfigManger.Configs = originalConfigs;
        }
    }

    [TestMethod]
    public void BuiltInPluginManifests_RestrictSdkRange_BlockLegacyClients_AndMatchProjectVersions()
    {
        var root = FindRepositoryRoot();
        var props = XDocument.Load(Path.Combine(root, "KitopiaVersion.props"));
        var kitopiaVersionText = props.Descendants("KitopiaVersion").Single().Value.Trim();
        var kitopiaVersion = NuGetVersion.Parse(kitopiaVersionText);
        Assert.AreEqual(kitopiaVersion, ConfigManger.Version);
        var sdk = NuGetVersion.Parse(ServiceManager.SdkVersion);
        Assert.AreEqual(2, sdk.Major);
        var nextMajorVersion = new NuGetVersion(sdk.Major + 1, 0, 0).ToNormalizedString();

        var manifestPaths = Directory.EnumerateDirectories(Path.Combine(root, "plugins"))
            .Select(dir => Path.Combine(dir, "manifest.json"))
            .Where(File.Exists)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        Assert.HasCount(6, manifestPaths);

        var projects = new Dictionary<string, (string Version, string Main)>(StringComparer.Ordinal);
        foreach (var manifestPath in manifestPaths)
        {
            using var template = JsonDocument.Parse(File.ReadAllText(manifestPath));
            var manifest = template.RootElement;
            foreach (var key in new[] { "Version", "Main", "ManifestVersion", "SdkVersion", "ScenarioNodes" })
                Assert.IsFalse(manifest.TryGetProperty(key, out _), $"{manifestPath} must leave {key} to PluginCore.");
            Assert.IsFalse(manifest.TryGetProperty("Dependencies", out var dependencies) &&
                           dependencies.TryGetProperty("Kitopia", out _), manifestPath);
            var projectPath = Directory.EnumerateFiles(Path.GetDirectoryName(manifestPath)!, "*.csproj").Single();
            var project = XDocument.Load(projectPath);
            Assert.IsTrue(project.Descendants("Import").Any(element =>
                ((string?)element.Attribute("Project"))?.EndsWith("/PluginCore.targets", StringComparison.Ordinal) == true), projectPath);
            var version = project.Descendants("Version").Single().Value.Trim();
            Assert.IsTrue(NuGetVersion.TryParse(version, out _), projectPath);
            var assemblyName = project.Descendants("AssemblyName").SingleOrDefault()?.Value ?? Path.GetFileNameWithoutExtension(projectPath);
            projects.Add(manifest.GetProperty("NameSign").GetString()!, (version, assemblyName + ".dll"));
        }

        // This assembly references official plugins: inspect their actual build output, not a source template.
        using var output = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "manifest.json")));
        var generated = output.RootElement.Deserialize<PluginManifest>()!;
        var expected = projects[generated.NameSign];
        Assert.AreEqual(expected.Version, generated.Version);
        Assert.AreEqual(expected.Main, generated.Main);
        Assert.AreEqual(2, generated.ManifestVersion);
        Assert.AreEqual("[0.0.0]", generated.Dependencies["Kitopia"]);
        Assert.IsFalse(PluginDependencyService.VersionInRange(kitopiaVersionText, generated.Dependencies["Kitopia"]));
        var nodes = output.RootElement.GetProperty("ScenarioNodes").Deserialize<string[]>()!;
        CollectionAssert.AreEqual(nodes.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(), nodes);
        if (generated.NameSign == "kitopiaex") CollectionAssert.Contains(nodes, "dictionary.keys");
        else Assert.IsEmpty(nodes);
        Assert.IsNotNull(generated.SdkVersion);
        Assert.AreEqual($"[{sdk.ToNormalizedString()},{nextMajorVersion}-0)", generated.SdkVersion);
        Assert.IsTrue(PluginDependencyService.SupportsHost(generated.ManifestVersion, generated.SdkVersion, generated.Dependencies));
        Assert.IsFalse(PluginDependencyService.VersionInRange(nextMajorVersion + "-rc.1", generated.SdkVersion));
        Assert.IsFalse(PluginDependencyService.VersionInRange(nextMajorVersion, generated.SdkVersion));
        Assert.IsFalse(PluginDependencyService.VersionInRange("1.4.4", generated.SdkVersion));

        CollectionAssert.AreEquivalent(
            new[]
            {
                "kitopiaex",
                "kitopiaffmpeg",
                "kitopiasemanticsearch",
                "kitopiaonnxruntimecpu",
                "kitopiaonnxruntimecuda",
                "kitopiaonnxruntimeopenvino"
            },
            projects.Keys.ToArray());
    }

    private static string FindRepositoryRoot()
    {
        foreach (var startPath in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var directory = new DirectoryInfo(startPath);
            while (directory is not null)
            {
                if (File.Exists(Path.Combine(directory.FullName, "Kitopia.sln")))
                {
                    return directory.FullName;
                }

                directory = directory.Parent;
            }
        }

        throw new DirectoryNotFoundException("Could not locate Kitopia.sln.");
    }
}
