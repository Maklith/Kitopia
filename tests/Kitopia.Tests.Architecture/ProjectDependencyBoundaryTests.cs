using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace KitopiaTest.Architecture;

[TestClass]
public sealed class ProjectDependencyBoundaryTests
{
    private static readonly string[] MobileProjects =
    [
        "src/Mobile/Kitopia.Mobile/Kitopia.Mobile.csproj",
        "src/Mobile/Kitopia.Mobile.Android/Kitopia.Mobile.Android.csproj",
        "src/Mobile/Kitopia.Mobile.iOS/Kitopia.Mobile.iOS.csproj"
    ];

    private static readonly string[] SharedFeatureProjects =
    [
        "src/Kitopia.Feature/Kitopia.Feature.csproj",
        "src/Kitopia.Feature.Avalonia/Kitopia.Feature.Avalonia.csproj"
    ];

    private static readonly string[] DesktopHostProjects =
    [
        "src/Kitopia.Desktop.Abstractions/Kitopia.Desktop.Abstractions.csproj",
        "src/Kitopia.Desktop.Features/Kitopia.Desktop.Features.csproj",
        "src/Kitopia.Desktop.PluginSdk/Kitopia.Desktop.PluginSdk.csproj",
        "src/Kitopia.Desktop.Platform.Windows/Kitopia.Desktop.Platform.Windows.csproj",
        "src/Kitopia.Desktop.Platform.Linux/Kitopia.Desktop.Platform.Linux.csproj",
        "src/Kitopia.Desktop/Kitopia.Desktop.csproj"
    ];

    private static readonly string[] DesktopHostAssemblyNames =
    [
        "Kitopia.Desktop.Abstractions",
        "Kitopia.Desktop.Features",
        "PluginCore",
        "Kitopia.Desktop.Platform.Windows",
        "Kitopia.Desktop.Platform.Linux",
        "Kitopia.Desktop"
    ];

    private static readonly string[] MobileAssemblyNames =
    [
        "Kitopia.Mobile",
        "Kitopia.Mobile.Android",
        "Kitopia.Mobile.iOS"
    ];

    private static readonly HashSet<string> LinkedFileItemTypes = new(StringComparer.Ordinal)
    {
        "Compile",
        "AvaloniaResource",
        "AndroidResource",
        "Content",
        "None",
        "EmbeddedResource",
        "Resource"
    };

    private static readonly Regex DesktopLifetimePattern = new(
        @"\b(?:IClassicDesktopStyleApplicationLifetime|ClassicDesktopStyleApplicationLifetime|Avalonia\.Desktop)\b",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    [TestMethod]
    public void ProjectReferences_RespectArchitectureBoundaries()
    {
        var repositoryRoot = FindRepositoryRoot();
        var graph = new ProjectReferenceGraph(repositoryRoot);
        var violations = new List<string>();

        AddForbiddenDependencyViolations(
            graph,
            violations,
            MobileProjects,
            DesktopHostProjects,
            "mobile projects must not depend on desktop host or plugin projects");

        AddForbiddenDependencyViolations(
            graph,
            violations,
            SharedFeatureProjects,
            [.. DesktopHostProjects, .. MobileProjects],
            "shared feature projects must remain independent of desktop and mobile hosts");

        AddForbiddenDependencyViolations(
            graph,
            violations,
            ["src/Kitopia.Desktop.PluginSdk/Kitopia.Desktop.PluginSdk.csproj"],
            [
                "src/Kitopia.Desktop.Abstractions/Kitopia.Desktop.Abstractions.csproj",
                "src/Kitopia.Desktop.Features/Kitopia.Desktop.Features.csproj",
                "src/Kitopia.Desktop.Platform.Windows/Kitopia.Desktop.Platform.Windows.csproj",
                "src/Kitopia.Desktop.Platform.Linux/Kitopia.Desktop.Platform.Linux.csproj",
                "src/Kitopia.Desktop/Kitopia.Desktop.csproj",
                .. MobileProjects
            ],
            "the plugin SDK must not depend on a host or platform implementation");

        AddForbiddenDependencyViolations(
            graph,
            violations,
            ["src/Kitopia.Desktop.Features/Kitopia.Desktop.Features.csproj"],
            [
                "src/Kitopia.Desktop.Platform.Windows/Kitopia.Desktop.Platform.Windows.csproj",
                "src/Kitopia.Desktop.Platform.Linux/Kitopia.Desktop.Platform.Linux.csproj",
                .. MobileProjects
            ],
            "the desktop feature project must not depend on a platform implementation or mobile host");

        AddForbiddenDependencyViolations(
            graph,
            violations,
            ["src/Kitopia.Desktop.Platform.Windows/Kitopia.Desktop.Platform.Windows.csproj"],
            ["src/Kitopia.Desktop.Platform.Linux/Kitopia.Desktop.Platform.Linux.csproj", .. MobileProjects],
            "the Windows adapter must not depend on Linux or mobile projects");

        AddForbiddenDependencyViolations(
            graph,
            violations,
            ["src/Kitopia.Desktop.Platform.Linux/Kitopia.Desktop.Platform.Linux.csproj"],
            ["src/Kitopia.Desktop.Platform.Windows/Kitopia.Desktop.Platform.Windows.csproj", .. MobileProjects],
            "the Linux adapter must not depend on Windows or mobile projects");

        AddForbiddenDependencyViolations(
            graph,
            violations,
            ["src/Kitopia.Desktop/Kitopia.Desktop.csproj"],
            MobileProjects,
            "the desktop composition root must not depend on a mobile host");

        AssertNoViolations(violations);
    }

    [TestMethod]
    public void BluetoothProject_IsIncludedInEverySolutionBuildConfiguration()
    {
        var solution = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "Kitopia.sln"));
        var project = Regex.Match(solution,
            "Project\\(\"[^\"]+\"\\) = \"Kitopia\\.Bluetooth\", \"src\\\\Kitopia\\.Bluetooth\\\\Kitopia\\.Bluetooth\\.csproj\", \"(?<id>\\{[^}]+\\})\"");
        Assert.IsTrue(project.Success, "The IDE must schedule the Bluetooth project before its consumers.");
        var id = project.Groups["id"].Value;
        var configurations = Regex.Match(solution,
            @"GlobalSection\(SolutionConfigurationPlatforms\)[^\r\n]*\r?\n(?<entries>[\s\S]*?)\s*EndGlobalSection");
        Assert.IsTrue(configurations.Success);
        foreach (var line in configurations.Groups["entries"].Value.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var configuration = line.Split('=')[0].Trim();
            var active = Regex.Match(solution,
                @"(?m)^\s*" + Regex.Escape(id + "." + configuration + ".ActiveCfg") + @" = (?<value>[^\r\n]+)");
            Assert.IsTrue(active.Success, configuration);
            StringAssert.Contains(solution, id + "." + configuration + ".Build.0 = " + active.Groups["value"].Value);
        }
    }

    [TestMethod]
    public void WindowsBluetooth_IsOwnedByMainAppPlatform_NotCompanion()
    {
        var root = FindRepositoryRoot();
        var windowsProject = XDocument.Load(ToAbsolutePath(root,
            "src/Kitopia.Desktop.Platform.Windows/Kitopia.Desktop.Platform.Windows.csproj"));
        Assert.IsTrue(windowsProject.Descendants().Any(element => element.Name.LocalName == "ProjectReference" &&
            element.Attribute("Include")?.Value.Replace('\\', '/').EndsWith("/Kitopia.Bluetooth/Kitopia.Bluetooth.csproj", StringComparison.Ordinal) == true));
        Assert.IsTrue(File.Exists(ToAbsolutePath(root,
            "src/Kitopia.Desktop.Platform.Windows/Bluetooth/WindowsBleHostingManager.cs")));
        var companionProject = XDocument.Load(ToAbsolutePath(root,
            "src/Kitopia.StoreCompanion/Kitopia.StoreCompanion.csproj"));
        Assert.IsFalse(companionProject.Descendants().Any(element => element.Name.LocalName is "ProjectReference" or "PackageReference" &&
            (element.Attribute("Include")?.Value.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase) == true ||
             element.Attribute("Include")?.Value.Contains("Shiny", StringComparison.OrdinalIgnoreCase) == true)));
        foreach (var manifest in new[] { "Package.appxmanifest", "Package.debug.appxmanifest" })
        {
            var document = XDocument.Load(ToAbsolutePath(root, "src/Kitopia.StoreCompanionPacking/" + manifest));
            Assert.IsFalse(document.Descendants().Any(element => element.Name.LocalName == "DeviceCapability" &&
                element.Attribute("Name")?.Value == "bluetooth"), manifest);
        }
        Assert.IsFalse(Directory.Exists(ToAbsolutePath(root, "src/Kitopia.Bluetooth/Broker")));
        Assert.IsFalse(Directory.Exists(ToAbsolutePath(root, "src/Kitopia.StoreCompanion/Bluetooth")));
    }

    [TestMethod]
    public void LinuxBluetoothPackages_AreOwnedByLinuxAdapter()
    {
        var root = FindRepositoryRoot();
        var expected = new[] { "Shiny.BluetoothLE.Linux", "Shiny.BluetoothLE.Hosting.Linux" };
        foreach (var project in new[]
                 {
                     "src/Kitopia.Desktop/Kitopia.Desktop.csproj",
                     "src/Kitopia.Bluetooth/Kitopia.Bluetooth.csproj",
                     "src/Kitopia.Desktop.Platform.Windows/Kitopia.Desktop.Platform.Windows.csproj"
                 })
        {
            var packages = XDocument.Load(ToAbsolutePath(root, project)).Descendants()
                .Where(element => element.Name.LocalName == "PackageReference")
                .Select(element => element.Attribute("Include")?.Value).ToArray();
            Assert.IsFalse(expected.Any(package => packages.Contains(package)), project);
        }

        var linuxPackages = XDocument.Load(ToAbsolutePath(root,
                "src/Kitopia.Desktop.Platform.Linux/Kitopia.Desktop.Platform.Linux.csproj"))
            .Descendants().Where(element => element.Name.LocalName == "PackageReference")
            .Select(element => element.Attribute("Include")?.Value).ToArray();
        Assert.IsTrue(expected.All(package => linuxPackages.Contains(package)));
    }

    [TestMethod]
    public void DesktopFeaturesProject_ReferencesOnlyItsApprovedDependencies()
    {
        var repositoryRoot = FindRepositoryRoot();
        var projectPath = ToAbsolutePath(
            repositoryRoot,
            "src/Kitopia.Desktop.Features/Kitopia.Desktop.Features.csproj");
        var projectDirectory = Path.GetDirectoryName(projectPath)!;
        var document = XDocument.Load(projectPath);
        var references = document.Descendants()
            .Where(element => element.Name.LocalName == "ProjectReference")
            .Select(element => element.Attribute("Include")?.Value)
            .Where(include => !string.IsNullOrWhiteSpace(include))
            .Select(include => Path.GetFullPath(Path.Combine(projectDirectory, NormalizeSeparators(include!))))
            .Select(path => ToRepositoryPath(repositoryRoot, path))
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        CollectionAssert.AreEqual(
            new[]
            {
                "external/NodifyM.Avalonia/NodifyM.Avalonia/NodifyM.Avalonia.csproj",
                "external/PinyinM.NET/Pinyin.NET/Pinyin.NET.csproj",
                "src/Kitopia.Desktop.Abstractions/Kitopia.Desktop.Abstractions.csproj",
                "src/Kitopia.Desktop.PluginSdk/Kitopia.Desktop.PluginSdk.csproj",
                "src/Kitopia.Feature.Avalonia/Kitopia.Feature.Avalonia.csproj",
                "src/Kitopia.Feature/Kitopia.Feature.csproj"
            },
            references);
    }

    [TestMethod]
    public void SharedAndMobileProjects_DoNotLinkDesktopFilesOrResources()
    {
        var repositoryRoot = FindRepositoryRoot();
        var protectedProjects = SharedFeatureProjects.Concat(MobileProjects);
        var forbiddenSourceRoots = DesktopHostProjects
            .Select(project => Path.GetDirectoryName(ToAbsolutePath(repositoryRoot, project))!)
            .ToArray();
        var violations = new List<string>();

        foreach (var project in protectedProjects)
        {
            var projectPath = ToAbsolutePath(repositoryRoot, project);
            var document = XDocument.Load(projectPath);
            var projectDirectory = Path.GetDirectoryName(projectPath)!;

            foreach (var linkedItem in document.Descendants()
                         .Where(element => LinkedFileItemTypes.Contains(element.Name.LocalName)))
            {
                var include = linkedItem.Attribute("Include")?.Value ?? linkedItem.Attribute("Update")?.Value;
                if (string.IsNullOrWhiteSpace(include) ||
                    include.Contains("$(", StringComparison.Ordinal) ||
                    include.IndexOfAny(['*', '?']) >= 0)
                {
                    continue;
                }

                var includedPath = Path.GetFullPath(Path.Combine(projectDirectory, NormalizeSeparators(include)));
                var forbiddenRoot = forbiddenSourceRoots.FirstOrDefault(root => IsWithin(includedPath, root));
                if (forbiddenRoot is null)
                {
                    continue;
                }

                violations.Add(
                    $"{ToRepositoryPath(repositoryRoot, projectPath)} links desktop {linkedItem.Name.LocalName} item " +
                    $"{ToRepositoryPath(repositoryRoot, includedPath)}");
            }
        }

        AssertNoViolations(violations);
    }

    [TestMethod]
    public void SharedAvaloniaSource_DoesNotUseDesktopLifetimeOrWindow()
    {
        var repositoryRoot = FindRepositoryRoot();
        var projectPath = ToAbsolutePath(
            repositoryRoot,
            "src/Kitopia.Feature.Avalonia/Kitopia.Feature.Avalonia.csproj");
        var projectDirectory = Path.GetDirectoryName(projectPath)!;
        var buildOutputDirectories = new[]
        {
            Path.Combine(projectDirectory, "bin"),
            Path.Combine(projectDirectory, "obj")
        };
        var forbiddenMarkers = new (string Description, Regex Pattern)[]
        {
            (
                "classic desktop application lifetime",
                new Regex(@"\bIClassicDesktopStyleApplicationLifetime\b", RegexOptions.CultureInvariant)),
            (
                "desktop application lifetime namespace",
                new Regex(@"\bAvalonia\.Controls\.ApplicationLifetimes\b", RegexOptions.CultureInvariant)),
            (
                "Avalonia Window type",
                new Regex(@"(?<![A-Za-z0-9_])(?:Avalonia\.Controls\.)?Window(?![A-Za-z0-9_])", RegexOptions.CultureInvariant))
        };
        var violations = new List<string>();

        foreach (var sourcePath in Directory.EnumerateFiles(projectDirectory, "*", SearchOption.AllDirectories)
                     .Where(path => path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) ||
                                    path.EndsWith(".axaml", StringComparison.OrdinalIgnoreCase))
                     .Where(path => buildOutputDirectories.All(directory => !IsWithin(path, directory))))
        {
            var lines = File.ReadAllLines(sourcePath);
            for (var index = 0; index < lines.Length; index++)
            {
                foreach (var marker in forbiddenMarkers)
                {
                    if (!marker.Pattern.IsMatch(lines[index]))
                    {
                        continue;
                    }

                    violations.Add(
                        $"{ToRepositoryPath(repositoryRoot, sourcePath)}:{index + 1} uses {marker.Description}");
                }
            }
        }

        AssertNoViolations(violations);
    }

    [TestMethod]
    public void SharedAndMobileProjects_DoNotReferenceForbiddenAssemblies()
    {
        var repositoryRoot = FindRepositoryRoot();
        var violations = new List<string>();

        foreach (var project in SharedFeatureProjects.Concat(MobileProjects))
        {
            var projectPath = ToAbsolutePath(repositoryRoot, project);
            var document = XDocument.Load(projectPath);
            var forbiddenAssemblies = SharedFeatureProjects.Contains(project, StringComparer.OrdinalIgnoreCase)
                ? DesktopHostAssemblyNames.Concat(MobileAssemblyNames)
                : DesktopHostAssemblyNames;
            var forbiddenSet = forbiddenAssemblies.ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var reference in document.Descendants()
                         .Where(element => element.Name.LocalName == "Reference"))
            {
                var include = reference.Attribute("Include")?.Value;
                var assemblyName = include?.Split(',', 2)[0].Trim();
                if (!string.IsNullOrWhiteSpace(assemblyName) && forbiddenSet.Contains(assemblyName))
                {
                    violations.Add($"{project} references forbidden assembly {assemblyName}");
                }

                var hintPath = reference.Elements()
                    .FirstOrDefault(element => element.Name.LocalName == "HintPath")
                    ?.Value;
                if (string.IsNullOrWhiteSpace(hintPath) || hintPath.Contains("$(", StringComparison.Ordinal))
                {
                    continue;
                }

                var hintedAssemblyName = Path.GetFileNameWithoutExtension(hintPath);
                if (forbiddenSet.Contains(hintedAssemblyName))
                {
                    violations.Add($"{project} references forbidden assembly through HintPath {hintPath}");
                }
            }
        }

        AssertNoViolations(violations);
    }

    [TestMethod]
    public void SharedAndMobileSource_DoesNotUseHostNamespacesOrDesktopLifetime()
    {
        var repositoryRoot = FindRepositoryRoot();
        var violations = new List<string>();

        foreach (var project in SharedFeatureProjects.Concat(MobileProjects))
        {
            var projectPath = ToAbsolutePath(repositoryRoot, project);
            var projectDirectory = Path.GetDirectoryName(projectPath)!;
            var forbiddenNamespaces = SharedFeatureProjects.Contains(project, StringComparer.OrdinalIgnoreCase)
                ? new[] { "Core", "PluginCore", "KitopiaAvalonia", "Kitopia.Mobile", "Kitopia.Desktop" }
                : new[] { "Core", "PluginCore", "KitopiaAvalonia", "Kitopia.Desktop" };

            foreach (var sourcePath in EnumerateProjectSourceFiles(projectDirectory))
            {
                var lines = File.ReadAllLines(sourcePath);
                for (var index = 0; index < lines.Length; index++)
                {
                    var line = lines[index];
                    var forbiddenNamespace = forbiddenNamespaces.FirstOrDefault(root => UsesNamespace(line, root));
                    if (forbiddenNamespace is not null)
                    {
                        violations.Add(
                            $"{ToRepositoryPath(repositoryRoot, sourcePath)}:{index + 1} uses forbidden namespace " +
                            forbiddenNamespace);
                    }

                    if (DesktopLifetimePattern.IsMatch(line))
                    {
                        violations.Add(
                            $"{ToRepositoryPath(repositoryRoot, sourcePath)}:{index + 1} uses desktop application lifetime");
                    }
                }
            }
        }

        AssertNoViolations(violations);
    }

    private static void AddForbiddenDependencyViolations(
        ProjectReferenceGraph graph,
        ICollection<string> violations,
        IEnumerable<string> owners,
        IEnumerable<string> forbiddenDependencies,
        string reason)
    {
        foreach (var owner in owners)
        {
            foreach (var forbiddenDependency in forbiddenDependencies)
            {
                var path = graph.FindPath(owner, forbiddenDependency);
                if (path is null)
                {
                    continue;
                }

                violations.Add($"{string.Join(" -> ", path)} ({reason})");
            }
        }
    }

    private static void AssertNoViolations(IReadOnlyCollection<string> violations)
    {
        if (violations.Count == 0)
        {
            return;
        }

        Assert.Fail("Project architecture boundary violations:" + Environment.NewLine +
                    string.Join(Environment.NewLine, violations.Select(violation => $"- {violation}")));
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

        throw new DirectoryNotFoundException(
            "Could not locate the repository root containing Kitopia.sln from the test process.");
    }

    private static string ToAbsolutePath(string repositoryRoot, string repositoryPath)
    {
        return Path.GetFullPath(Path.Combine(repositoryRoot, NormalizeSeparators(repositoryPath)));
    }

    private static string NormalizeSeparators(string path)
    {
        return path.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
    }

    private static bool IsWithin(string path, string directory)
    {
        var relativePath = Path.GetRelativePath(directory, path);
        return relativePath != ".." &&
               !relativePath.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
               !Path.IsPathRooted(relativePath);
    }

    private static IEnumerable<string> EnumerateProjectSourceFiles(string projectDirectory)
    {
        return Directory.EnumerateFiles(projectDirectory, "*", SearchOption.AllDirectories)
            .Where(path =>
            {
                var extension = Path.GetExtension(path);
                return extension.Equals(".cs", StringComparison.OrdinalIgnoreCase) ||
                       extension.Equals(".axaml", StringComparison.OrdinalIgnoreCase);
            })
            .Where(path => !HasDirectorySegment(path, "bin") && !HasDirectorySegment(path, "obj"));
    }

    private static bool HasDirectorySegment(string path, string segment)
    {
        return path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Contains(segment, StringComparer.OrdinalIgnoreCase);
    }

    private static bool UsesNamespace(string line, string namespaceRoot)
    {
        var escapedRoot = Regex.Escape(namespaceRoot);
        return Regex.IsMatch(
            line,
            $@"(?:^\s*(?:global\s+)?using\s+(?:(?:static\s+)|(?:[A-Za-z_][A-Za-z0-9_]*\s*=\s*))?(?:global::)?{escapedRoot}(?:\.|;))|" +
            $@"(?<![A-Za-z0-9_.])(?:global::)?{escapedRoot}\.|" +
            $@"clr-namespace:{escapedRoot}(?:\.|;)|assembly={escapedRoot}(?:[;\""']|$)",
            RegexOptions.CultureInvariant);
    }

    private static string ToRepositoryPath(string repositoryRoot, string path)
    {
        return Path.GetRelativePath(repositoryRoot, path).Replace('\\', '/');
    }

    private sealed class ProjectReferenceGraph(string repositoryRoot)
    {
        private readonly Dictionary<string, IReadOnlyList<string>> _references =
            new(StringComparer.OrdinalIgnoreCase);

        public IReadOnlyList<string>? FindPath(string owner, string forbiddenDependency)
        {
            var ownerPath = ToAbsolutePath(repositoryRoot, owner);
            var forbiddenPath = ToAbsolutePath(repositoryRoot, forbiddenDependency);
            var pending = new Queue<IReadOnlyList<string>>();
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ownerPath };
            pending.Enqueue([ownerPath]);

            while (pending.TryDequeue(out var currentPath))
            {
                var currentProject = currentPath[^1];
                foreach (var reference in GetReferences(currentProject))
                {
                    if (!visited.Add(reference))
                    {
                        continue;
                    }

                    var candidatePath = currentPath.Append(reference).ToArray();
                    if (string.Equals(reference, forbiddenPath, StringComparison.OrdinalIgnoreCase))
                    {
                        return candidatePath
                            .Select(path => ToRepositoryPath(repositoryRoot, path))
                            .ToArray();
                    }

                    pending.Enqueue(candidatePath);
                }
            }

            return null;
        }

        private IReadOnlyList<string> GetReferences(string projectPath)
        {
            if (_references.TryGetValue(projectPath, out var references))
            {
                return references;
            }

            if (!File.Exists(projectPath))
            {
                throw new FileNotFoundException("An architecture boundary project does not exist.", projectPath);
            }

            var projectDirectory = Path.GetDirectoryName(projectPath)!;
            var document = XDocument.Load(projectPath);
            references = document.Descendants()
                .Where(element => element.Name.LocalName == "ProjectReference")
                .Select(element => element.Attribute("Include")?.Value)
                .Where(include => !string.IsNullOrWhiteSpace(include))
                .Select(include => include!)
                .Where(include => !include.Contains("$(", StringComparison.Ordinal))
                .Select(include => Path.GetFullPath(Path.Combine(projectDirectory, NormalizeSeparators(include))))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            _references.Add(projectPath, references);
            return references;
        }
    }
}
