using PluginCore;

namespace Kitopia.Desktop.Features.Services.Plugin;

public sealed class PluginManifest
{
    public int ManifestVersion { get; init; } = 1;
    public string? SdkVersion { get; init; }
    public required string Name { get; init; }
    public required string NameSign { get; init; }
    public required string Version { get; init; }
    public required string Description { get; init; }
    public required string Main { get; init; }
    /// <summary>NuGet dependency ranges, for example [1.0.0,2.0.0), [1.2.3], or *.</summary>
    public Dictionary<string, string> Dependencies { get; init; } = [];
    public Dictionary<string, string> OptionalDependencies { get; init; } = [];
    public Dictionary<string, string> OptionalDependencyDescriptions { get; init; } = [];
    public List<string>? SupportedPlatforms { get; init; }

    public PluginBaseInfo ToPluginBaseInfo() => new()
    {
        ManifestVersion = ManifestVersion,
        SdkVersion = SdkVersion,
        Name = Name,
        NameSign = NameSign,
        Version = Version,
        Description = Description,
        Main = Main,
        Dependencies = Dependencies,
        OptionalDependencies = OptionalDependencies,
        OptionalDependencyDescriptions = OptionalDependencyDescriptions
    };
}
