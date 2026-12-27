using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.VisualStudio.TestTools.UnitTesting;

[TestClass]
public sealed class PluginManifestTests
{
    [TestMethod]
    [DataRow("valid")]
    [DataRow("NameSign")]
    [DataRow("Version")]
    [DataRow("Main")]
    [DataRow("SdkVersion")]
    [DataRow("ManifestVersion")]
    [DataRow("Dependencies")]
    [DataRow("ScenarioNodes")]
    [DataRow("duplicate")]
    [DataRow("unsorted")]
    [DataRow("padded")]
    [DataRow("oversized")]
    [DataRow("missing-entry")]
    [DataRow("renamed-entry")]
    [DataRow("stale-entry")]
    public void StampPublishedManifestPlatforms_ValidatesCompiledOutputBeforeStamping(string scenario)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var assembly = typeof(PluginManifestTests).Assembly.Location;
            var version = FileVersionInfo.GetVersionInfo(assembly).ProductVersion!.Split('+')[0];
            var assemblyName = scenario == "renamed-entry" ? "Wrong.Entry" : Path.GetFileNameWithoutExtension(assembly);
            var project = Path.Combine(directory.FullName, "Plugin.csproj");
            File.WriteAllText(project, $"<Project><PropertyGroup><Version>{version}</Version><AssemblyName>{assemblyName}</AssemblyName></PropertyGroup></Project>");
            var path = Path.Combine(directory.FullName, "manifest.json");
            File.WriteAllText(path, """{"NameSign":"test","Dependencies":{"service":"1.0"}}""");
            var contract = Build.ReadPluginContract(project, "test", "[2.0.0,3.0.0-0)");
            Assert.AreEqual(assemblyName + ".dll", contract.Main);
            Assert.AreEqual(version, contract.Version);
            if (scenario != "missing-entry") File.Copy(assembly, Path.Combine(directory.FullName, contract.Main));
            if (scenario == "stale-entry") contract = contract with { Version = "42.1.0" };
            var node = new JsonObject
            {
                ["NameSign"] = contract.NameSign,
                ["Version"] = contract.Version,
                ["Main"] = contract.Main,
                ["SdkVersion"] = contract.SdkRange,
                ["ManifestVersion"] = 2,
                ["Dependencies"] = new JsonObject { ["Kitopia"] = "[0.0.0]", ["service"] = "1.0" },
                ["ScenarioNodes"] = new JsonArray("alias", "node")
            };
            switch (scenario)
            {
                case "duplicate": node["ScenarioNodes"] = new JsonArray("node", "node"); break;
                case "unsorted": node["ScenarioNodes"] = new JsonArray("node", "alias"); break;
                case "padded": node["ScenarioNodes"] = new JsonArray(" node"); break;
                case "oversized": node["ScenarioNodes"] = new JsonArray(new string('n', 257)); break;
                default: node.Remove(scenario); break;
            }
            var before = node.ToJsonString();
            File.WriteAllText(path, before);
            void Stamp() => Build.StampPublishedManifestPlatforms(path, contract, ["win-arm64"]);
            if (scenario == "valid")
            {
                Stamp();
                node["SupportedPlatforms"] = new JsonArray("win-arm64");
                Assert.IsTrue(JsonNode.DeepEquals(node, JsonNode.Parse(File.ReadAllText(path))));
            }
            else
            {
                Assert.ThrowsExactly<InvalidDataException>(Stamp);
                Assert.AreEqual(before, File.ReadAllText(path));
            }
        }
        finally
        {
            directory.Delete(true);
        }
    }
}
