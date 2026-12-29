using System.Collections.Concurrent;
using Kitopia.Desktop.Features.Services.Config;
using NuGet.Versioning;
using PluginCore;

namespace Kitopia.Desktop.Features.Services.Plugin;

public class PluginDependencyService
{
    public enum VersionCheckResult
    {
        依赖正常,
        依赖不存在,
        依赖远端不存在,
        依赖下载失败,
        依赖未启用,
        依赖版本不匹配,
        Kitopia版本不匹配
    }

    public static bool VersionInRange(string version, string range)
    {
        return NuGetVersion.TryParse(version, out var parsedVersion) &&
               VersionRange.TryParse(range, out var parsedRange) &&
               SatisfiesDependency(parsedVersion, parsedRange);
    }

    // Only the v1 dictionary uses the product version. In v2 the old-reader guard is
    // validated and removed at the file boundary, never treated as a plugin dependency.
    internal static bool SupportsHost(int manifestVersion, string? sdkVersion,
        IReadOnlyDictionary<string, string> dependencies) => manifestVersion switch
    {
        1 => sdkVersion is null && (!dependencies.TryGetValue("Kitopia", out var range) ||
            VersionInRange(ConfigManger.Version.ToFullString(), range)),
        2 => sdkVersion is not null && VersionRange.TryParse(sdkVersion, out var sdk) &&
            sdk.HasLowerBound && sdk.HasUpperBound &&
            !sdk.IsFloating && SatisfiesDependency(NuGetVersion.Parse(ServiceManager.SdkVersion), sdk),
        _ => false
    };

    public static bool IsVersionNewer(string candidate, string current)
    {
        return NuGetVersion.TryParse(candidate, out var candidateVersion) &&
               NuGetVersion.TryParse(current, out var currentVersion) &&
               VersionComparer.VersionRelease.Compare(candidateVersion, currentVersion) > 0;
    }

    internal static string? SelectDependencyVersion(IEnumerable<string> versions, string range) =>
        SelectDependencyVersion(versions, [range]);

    internal static string? SelectDependencyVersion(IEnumerable<string> versions, IReadOnlyCollection<string> ranges)
    {
        if (ranges.Count == 0) return null;
        var parsedRanges = new List<VersionRange>(ranges.Count);
        foreach (var range in ranges)
        {
            if (!VersionRange.TryParse(range, out var parsedRange)) return null;
            parsedRanges.Add(parsedRange);
        }
        NuGetVersion? best = null;
        string? selected = null;
        foreach (var version in versions)
        {
            if (!NuGetVersion.TryParse(version, out var candidate) ||
                !parsedRanges.All(range => SatisfiesDependency(candidate, range)) ||
                !parsedRanges[0].IsBetter(best, candidate)) continue;
            best = candidate;
            selected = version;
        }
        return selected;
    }

    private static bool SatisfiesDependency(NuGetVersion version, VersionRange range)
    {
        // Preserve floating-pattern matching while using the same interval semantics for host and plugin versions.
        return range.Satisfies(version) && (range.Float is null || range.Float.Satisfies(version));
    }

    /// <summary>
    /// Checks dependencies for a set of plugins or a specific requirement.
    /// This method is pure and does not perform downloads or side effects.
    /// </summary>
    public static (bool CanLoad, ConcurrentDictionary<string, VersionCheckResult> Results) CheckDependencies(
        IEnumerable<PluginBaseInfo> availablePlugins, 
        Dictionary<string, string> dependencies, 
        IEnumerable<string> enabledPluginSignatures)
    {
        var results = new ConcurrentDictionary<string, VersionCheckResult>();
        var canLoad = true;
        var availableList = availablePlugins.ToList();
        var enabledSet = enabledPluginSignatures.ToHashSet();

        foreach (var (pluginSignName, verStr) in dependencies)
        {
            if (pluginSignName == "Kitopia")
            {
                if (!VersionInRange(ConfigManger.Version.ToString(), verStr))
                {
                    canLoad = false;
                    results.TryAdd(pluginSignName, VersionCheckResult.Kitopia版本不匹配);
                }
                continue;
            }

            var pluginInfo = availableList.FirstOrDefault(e => e.NameSign == pluginSignName);
            if (pluginInfo.NameSign is null)
            {
                canLoad = false;
                results.TryAdd(pluginSignName, VersionCheckResult.依赖不存在);
                continue;
            }

            if (!VersionInRange(pluginInfo.Version, verStr))
            {
                canLoad = false;
                results.TryAdd(pluginSignName, VersionCheckResult.依赖版本不匹配);
                continue;
            }

            if (!enabledSet.Contains(pluginSignName))
            {
                // Dependency exists but is not enabled
                canLoad = false;
                results.TryAdd(pluginSignName, VersionCheckResult.依赖未启用);
            }
        }

        return (canLoad, results);
    }
    
    public static (List<PluginLocalInfo> Sorted, List<PluginLocalInfo> Cyclic) SafeTopologicalSort(List<PluginLocalInfo> nodes)
    {
        var sorted = new List<PluginLocalInfo>();
        var nodeMap = nodes.ToDictionary(n => n.PluginBaseInfo.NameSign, n => n);
        var inDegree = nodes.ToDictionary(n => n.PluginBaseInfo.NameSign, n => 0);
        var adj = nodes.ToDictionary(n => n.PluginBaseInfo.NameSign, n => new List<string>());

        // 构建图和入度
        foreach (var node in nodes)
        {
            foreach (var dep in node.PluginBaseInfo.Dependencies)
            {
                if (dep.Key == "Kitopia") continue;

                if (nodeMap.ContainsKey(dep.Key))
                {
                    inDegree[node.PluginBaseInfo.NameSign]++;
                    adj[dep.Key].Add(node.PluginBaseInfo.NameSign);
                }
            }
        }

        var queue = new Queue<PluginLocalInfo>();
        foreach (var node in nodes)
        {
            if (inDegree[node.PluginBaseInfo.NameSign] == 0)
            {
                queue.Enqueue(node);
            }
        }

        while (queue.Count > 0)
        {
            var u = queue.Dequeue();
            sorted.Add(u);

            if (adj.TryGetValue(u.PluginBaseInfo.NameSign, out var neighbors))
            {
                foreach (var vName in neighbors)
                {
                    inDegree[vName]--;
                    if (inDegree[vName] == 0)
                    {
                        queue.Enqueue(nodeMap[vName]);
                    }
                }
            }
        }

        var sortedIds = sorted.Select(x => x.PluginBaseInfo.NameSign).ToHashSet();
        var cyclic = nodes.Where(x => !sortedIds.Contains(x.PluginBaseInfo.NameSign)).ToList();

        return (sorted, cyclic);
    }

    public static List<PluginLocalInfo> TopologicalSort(List<PluginLocalInfo> nodes)
    {
        var sorted = new List<PluginLocalInfo>();
        var visited = new HashSet<string>();
        var processing = new HashSet<string>();
        var nodeMap = nodes.ToDictionary(n => n.PluginBaseInfo.NameSign, n => n);

        void Visit(PluginLocalInfo node)
        {
            var id = node.PluginBaseInfo.NameSign;
            if (processing.Contains(id))
            {
                throw new Exception($"检测到循环依赖: {id}");
            }

            if (visited.Contains(id))
            {
                return;
            }

            processing.Add(id);

            foreach (var dep in node.PluginBaseInfo.Dependencies)
            {
                if (dep.Key == "Kitopia") continue;

                if (nodeMap.TryGetValue(dep.Key, out var depNode))
                {
                    Visit(depNode);
                }
            }

            processing.Remove(id);
            visited.Add(id);
            sorted.Add(node);
        }

        foreach (var node in nodes)
        {
            Visit(node);
        }

        return sorted;
    }
    
    public static void GetAllDependentPlugins(PluginLocalInfo target, IEnumerable<PluginLocalInfo> allPlugins, HashSet<PluginLocalInfo> collected)
    {
        var directDeps = allPlugins.Where(p => p.PluginBaseInfo.Dependencies.ContainsKey(target.PluginBaseInfo.NameSign));
        foreach (var dep in directDeps)
        {
            if (collected.Add(dep))
            {
                GetAllDependentPlugins(dep, allPlugins, collected);
            }
        }
    }
}
