using System.Text;
using System.Text.Json;
using Kitopia.Desktop.Features.Mcp;
using Tomlyn;
using Tomlyn.Model;

namespace KitopiaTest.Services;

[TestClass]
public sealed class McpAgentTests
{
    private const string Url = "http://127.0.0.1:30513/mcp";
    private readonly DirectoryInfo _home = Directory.CreateTempSubdirectory("kitopia-mcp-");

    [TestCleanup]
    public void Cleanup() => _home.Delete(true);

    [TestMethod]
    public void Discover_UsesExistingUserDirectoriesAndOverrides()
    {
        Assert.IsEmpty(McpAgent.Discover(_home.FullName, _ => null));
        foreach (var dir in new[] { "custom", ".config/opencode", ".cursor", ".gemini", ".pi/agent", ".claude" })
            _home.CreateSubdirectory(dir);
        var path = Path.Combine(_home.FullName, ".config", "opencode", "opencode.jsonc");
        File.WriteAllText(path, "{}");
        var agents = McpAgent.Discover(_home.FullName, key => key == "CODEX_HOME" ? Path.Combine(_home.FullName, "custom") : null);
        Assert.HasCount(6, agents);
        Assert.AreEqual(path, Path.GetFullPath(agents.Single(a => a.Name == "OpenCode").ConfigPath));
        Assert.AreEqual(Path.Combine(_home.FullName, "custom", "config.toml"), agents.Single(a => a.Name == "Codex").ConfigPath);
        Assert.AreEqual(Path.Combine(_home.FullName, ".claude.json"), agents.Single(a => a.Name == "Claude Code").ConfigPath);
    }

    [TestMethod]
    [DataRow("Pi", "mcpServers", "url", "http")]
    [DataRow("Cursor", "mcpServers", "url", "http")]
    [DataRow("Claude Code", "mcpServers", "url", "http")]
    [DataRow("Gemini CLI", "mcpServers", "httpUrl", null)]
    [DataRow("OpenCode", "mcp", "url", "remote")]
    public void Configure_JsonKeepsOtherSettingsAndRotatesOnlyKitopia(string name, string section, string key, string? type)
    {
        var path = Path.Combine(_home.FullName, "config.json");
        var agent = new McpAgent(name, path);
        var comment = name == "OpenCode" ? "// keep\r\n" : "";
        const string other = "\"other\": { \"command\": \"示例\" }";
        File.WriteAllText(path, $"{{{comment}\"name\":\"中文\",\"{section}\":{{{other}}}}}", Encoding.UTF8);
        agent.Configure(Url, new string('A', 64));
        agent.Configure(Url.Replace("30513", "8888"), new string('B', 64));
        var text = File.ReadAllText(path);
        StringAssert.Contains(text, other);
        if (comment.Length > 0) StringAssert.Contains(text, comment);
        Assert.IsTrue(File.ReadAllBytes(path).AsSpan().StartsWith(Encoding.UTF8.Preamble));
        using var json = JsonDocument.Parse(text, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowDuplicateProperties = false });
        var entry = json.RootElement.GetProperty(section).GetProperty("kitopia");
        Assert.AreEqual("http://127.0.0.1:8888/mcp", entry.GetProperty(key).GetString());
        if (type != null) Assert.AreEqual(type, entry.GetProperty("type").GetString());
        Assert.AreEqual("Bearer " + new string('B', 64), entry.GetProperty("headers").GetProperty("Authorization").GetString());
    }

    [TestMethod]
    [DataRow("Pi")]
    [DataRow("Codex")]
    public void Configure_NewFileIsIdempotent(string name)
    {
        var agent = new McpAgent(name, Path.Combine(_home.FullName, "config"));
        agent.Configure(Url, new string('B', 64));
        var text = File.ReadAllText(agent.ConfigPath);
        StringAssert.Contains(text, Url);
        agent.Configure(Url, new string('B', 64));
        Assert.AreEqual(text, File.ReadAllText(agent.ConfigPath));
    }

    [TestMethod]
    public void Configure_CodexKeepsCommentsAndOtherTables()
    {
        var agent = new McpAgent("Codex", Path.Combine(_home.FullName, "config.toml"));
        const string previous = "# 原始文件\r\n[mcp_servers.other]\r\ncommand = 'example'\r\n";
        File.WriteAllText(agent.ConfigPath, previous);
        agent.Configure(Url, new string('A', 64));
        File.AppendAllText(agent.ConfigPath, "[features]\r\nenabled = true\r\n");
        agent.Configure(Url, new string('B', 64));
        var text = File.ReadAllText(agent.ConfigPath);
        StringAssert.StartsWith(text, previous);
        StringAssert.EndsWith(text, "[features]\r\nenabled = true\r\n");
        var root = TomlSerializer.Deserialize<TomlTable>(text)!;
        var section = (TomlTable)((TomlTable)root["mcp_servers"])["kitopia"];
        Assert.AreEqual(Url, section["url"]);
        Assert.AreEqual("Bearer " + new string('B', 64), ((TomlTable)section["http_headers"])["Authorization"]);
    }

    [TestMethod]
    [DataRow("Pi", "{\"mcpServers\":{\"other\":{\"command\":\"示例\"}}}")]
    [DataRow("Claude Code", "{\"projects\":{},\"mcpServers\":{}}")]
    [DataRow("Gemini CLI", "{\"mcpServers\":{}}")]
    [DataRow("OpenCode", "{\"mcp\":{/* comment, */\"other\":{},}}")]
    [DataRow("Cursor", "{\"mcpServers\":{\"other\":{}}}")]
    [DataRow("Codex", "[mcp_servers.other]\r\ncommand='example'\r\n")]
    public void Toggle_StatusTracksSavedEntryAndPreservesOtherSettings(string name, string original)
    {
        var agent = new McpAgent(name, Path.Combine(_home.FullName, "config"));
        File.WriteAllText(agent.ConfigPath, original);
        agent.ReadStatus();
        Assert.IsFalse(agent.IsConfigured);
        Assert.IsNull(agent.IssueKey);
        agent.Configure(Url, new string('A', 64));
        agent.ReadStatus();
        Assert.IsTrue(agent.IsConfigured);
        agent.Configure(null, null);
        agent.ReadStatus();
        Assert.IsFalse(agent.IsConfigured);
        Assert.IsNull(agent.IssueKey);
        Assert.AreEqual(original, File.ReadAllText(agent.ConfigPath));
    }

    [TestMethod]
    [DataRow("\"other\":{},", "")]
    [DataRow("\"other\":{}/* , */,", ",\"more\":{}")]
    [DataRow("", "// , keep\n,\"other\":{}")]
    [DataRow("", "/* , keep */, ")]
    public void Remove_JsoncHandlesReorderedAndTrailingCommas(string prefix, string suffix)
    {
        var agent = new McpAgent("OpenCode", Path.Combine(_home.FullName, "opencode.jsonc"));
        agent.Configure(Url, new string('A', 64));
        using var doc = JsonDocument.Parse(File.ReadAllText(agent.ConfigPath));
        var value = doc.RootElement.GetProperty("mcp").GetProperty("kitopia").GetRawText();
        File.WriteAllText(agent.ConfigPath, $"{{\"mcp\":{{{prefix}\"kitopia\":{value}{suffix}}}}}");
        agent.Configure(null, null);
        var after = File.ReadAllText(agent.ConfigPath);
        Assert.IsFalse(after.Contains("kitopia", StringComparison.Ordinal));
        Assert.AreEqual(suffix.Contains("keep"), after.Contains("keep"));
        Assert.AreEqual((prefix + suffix).Contains("other"), after.Contains("other"));
        Assert.AreEqual((prefix + suffix).Contains("more"), after.Contains("more"));
    }

    [TestMethod]
    public void Discover_AgentConfigsRemainIndependentAcrossRefreshAndRemoval()
    {
        _home.CreateSubdirectory(".pi/agent");
        _home.CreateSubdirectory(".codex");
        var agents = McpAgent.Discover(_home.FullName, _ => null);
        foreach (var agent in agents) agent.Configure(Url, new string('B', 64));
        agents = McpAgent.Discover(_home.FullName, _ => null);
        Assert.HasCount(2, agents);
        Assert.IsTrue(agents.All(agent => agent.IsConfigured));
        agents.Single(a => a.Name == "Pi").Configure(null, null);
        agents = McpAgent.Discover(_home.FullName, _ => null);
        Assert.IsFalse(agents.Single(a => a.Name == "Pi").IsConfigured);
        Assert.IsTrue(agents.Single(a => a.Name == "Codex").IsConfigured);
    }

    [TestMethod]
    [DataRow("Pi", "{bad")]
    [DataRow("Pi", "{\"mcpServers\":null}")]
    [DataRow("Pi", "{\"mcpServers\":{},\"mcpServers\":{}}")]
    [DataRow("Pi", "{\"mcpServers\":{\"kitopia\":{\"command\":\"other\"}}}")]
    [DataRow("Codex", "[broken")]
    [DataRow("Codex", "[[mcp_servers]]\ncommand='other'")]
    [DataRow("Codex", "mcp_servers = []")]
    [DataRow("Codex", "[mcp_servers.kitopia]\ncommand='other'")]
    public void Configure_InvalidOrConflictingFileIsUntouched(string name, string before)
    {
        var agent = new McpAgent(name, Path.Combine(_home.FullName, "config"));
        File.WriteAllText(agent.ConfigPath, before);
        agent.ReadStatus();
        Assert.IsFalse(agent.IsConfigured);
        Assert.IsNotNull(agent.IssueKey);
        Assert.Throws<Exception>(() => agent.Configure(null, null));
        Assert.Throws<Exception>(() => agent.Configure(Url, new string('A', 64)));
        Assert.AreEqual(before, File.ReadAllText(agent.ConfigPath));
        Assert.HasCount(1, _home.GetFiles());
    }
}
