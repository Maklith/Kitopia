using System.Text;
using System.Text.Json;
using Tomlyn;
using Tomlyn.Model;
using Tomlyn.Parsing;

namespace Kitopia.Desktop.Features.Mcp;

public sealed record McpAgent(string Name, string ConfigPath)
{
    public bool IsConfigured { get; private set; }
    public string? IssueKey { get; private set; }

    internal static McpAgent[] Discover(string home, Func<string, string?> environment)
    {
        if (!Path.IsPathFullyQualified(home)) return [];
        string Folder(string variable, string fallback) => environment(variable) is { Length: > 0 } path &&
            Path.IsPathFullyQualified(path) ? path : Path.Combine(home, fallback);

        var openCode = Path.Combine(Folder("XDG_CONFIG_HOME", ".config"), "opencode");
        var claude = Folder("CLAUDE_CONFIG_DIR", ".claude");
        var agents = new List<McpAgent>();
        void Add(string name, string folder, string file)
        {
            if (Directory.Exists(folder)) agents.Add(new(name, Path.Combine(folder, file)));
        }
        Add("Pi", Folder("PI_CODING_AGENT_DIR", ".pi/agent"), "mcp.json");
        Add("Codex", Folder("CODEX_HOME", ".codex"), "config.toml");
        var claudePath = Path.Combine(claude, ".claude.json");
        if (string.IsNullOrEmpty(environment("CLAUDE_CONFIG_DIR")) && !File.Exists(claudePath))
            claudePath = Path.Combine(home, ".claude.json");
        if (Directory.Exists(claude) || File.Exists(claudePath)) agents.Add(new("Claude Code", claudePath));
        Add("OpenCode", openCode, File.Exists(Path.Combine(openCode, "opencode.jsonc")) ? "opencode.jsonc" : "opencode.json");
        Add("Cursor", Path.Combine(home, ".cursor"), "mcp.json");
        Add("Gemini CLI", Path.Combine(home, ".gemini"), "settings.json");
        foreach (var agent in agents) agent.ReadStatus();
        return agents.ToArray();
    }

    internal void ReadStatus()
    {
        IsConfigured = false;
        IssueKey = null;
        try
        {
            var (text, _, _) = ReadFile();
            if (Name == "Codex") IsConfigured = FindTomlEntry(text) != null;
            else
            {
                using var document = ParseJson(text);
                IsConfigured = HasJsonEntry(document.RootElement);
            }
        }
        catch (InvalidDataException) { IssueKey = "lang.kitopia.mcp.agent_conflict"; }
        catch (Exception) { IssueKey = "lang.kitopia.mcp.agent_error"; }
    }

    private (string Text, byte[]? Original, UTF8Encoding Encoding) ReadFile()
    {
        var file = new FileInfo(ConfigPath);
        if (file.LinkTarget != null || file.Directory?.LinkTarget != null) throw new IOException();
        if (!file.Exists) return (string.Empty, null, new UTF8Encoding(false, true));
        var original = File.ReadAllBytes(ConfigPath);
        var utf8 = new UTF8Encoding(original.AsSpan().StartsWith(Encoding.UTF8.Preamble), true);
        return (utf8.GetString(original.AsSpan(utf8.Preamble.Length)), original, utf8);
    }

    // A null endpoint removes only an entry matching Kitopia's generated schema.
    internal void Configure(string? endpoint, string? token)
    {
        if (endpoint != null) ArgumentException.ThrowIfNullOrEmpty(token);
        var (text, original, utf8) = ReadFile();
        var authorization = "Bearer " + token;
        var updated = Name == "Codex" ? MergeToml(text, endpoint, authorization) : MergeJson(text, endpoint, authorization);
        if (updated == text) return;

        var temp = ConfigPath + $".{Guid.NewGuid():N}.tmp";
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try
        {
            using (var writer = new StreamWriter(temp, utf8, options)) writer.Write(updated);
            if (original != null)
            {
                // Agents can save their own settings while the desktop is open.
                if (!File.ReadAllBytes(ConfigPath).AsSpan().SequenceEqual(original)) throw new IOException();
                File.Replace(temp, ConfigPath, null);
            }
            else File.Move(temp, ConfigPath);
        }
        finally { File.Delete(temp); }
    }

    private static bool IsLocalEntry(string? url, string? header) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && url == $"http://127.0.0.1:{uri.Port}/mcp" &&
        header is { Length: 71 } && header.StartsWith("Bearer ", StringComparison.Ordinal) &&
        header.AsSpan(7).IndexOfAnyExcept("0123456789abcdefABCDEF") < 0;

    private string Section => Name == "OpenCode" ? "mcp" : "mcpServers";
    private string UrlKey => Name == "Gemini CLI" ? "httpUrl" : "url";

    private JsonElement JsonEntry(string endpoint, string authorization)
    {
        var entry = new Dictionary<string, object>
        {
            [UrlKey] = endpoint, ["headers"] = new { Authorization = authorization }
        };
        if (Name != "Gemini CLI") entry["type"] = Name == "OpenCode" ? "remote" : "http";
        if (Name == "OpenCode") entry["oauth"] = false;
        return JsonSerializer.SerializeToElement(entry);
    }

    private JsonDocument ParseJson(string text) => JsonDocument.Parse(string.IsNullOrWhiteSpace(text) ? "{}" : text,
        new JsonDocumentOptions
        {
            AllowDuplicateProperties = false, AllowTrailingCommas = Name == "OpenCode",
            CommentHandling = Name == "OpenCode" ? JsonCommentHandling.Skip : JsonCommentHandling.Disallow
        });

    private bool HasJsonEntry(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new JsonException();
        if (!root.TryGetProperty(Section, out var section)) return false;
        if (section.ValueKind != JsonValueKind.Object) throw new JsonException();
        if (!section.TryGetProperty("kitopia", out var old)) return false;
        if (old.ValueKind != JsonValueKind.Object || !old.TryGetProperty(UrlKey, out var url) ||
            !old.TryGetProperty("headers", out var headers) || headers.ValueKind != JsonValueKind.Object ||
            !headers.TryGetProperty("Authorization", out var auth) || !IsLocalEntry(url.GetString(), auth.GetString()) ||
            !JsonElement.DeepEquals(old, JsonEntry(url.GetString()!, auth.GetString()!)))
            throw new InvalidDataException();
        return true;
    }

    private string MergeJson(string text, string? endpoint, string authorization)
    {
        using var document = ParseJson(text);
        var configured = HasJsonEntry(document.RootElement);
        if (!configured && endpoint == null) return text;
        var value = endpoint == null ? null : JsonEntry(endpoint, authorization).GetRawText();
        var json = Encoding.UTF8.GetBytes(string.IsNullOrWhiteSpace(text) ? "{}" : text);
        // Splice only the managed property. Preserve comments, whitespace and other agents' settings verbatim.
        var reader = new Utf8JsonReader(json, new JsonReaderOptions { AllowTrailingCommas = Name == "OpenCode", CommentHandling = JsonCommentHandling.Skip });
        reader.Read();
        static bool Find(ref Utf8JsonReader reader, string name, out int propertyStart, out int previousEnd)
        {
            previousEnd = (int)reader.BytesConsumed;
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                propertyStart = (int)reader.TokenStartIndex;
                var match = reader.ValueTextEquals(name);
                reader.Read();
                if (match) return true;
                reader.Skip();
                previousEnd = (int)reader.BytesConsumed;
            }
            propertyStart = -1;
            return false;
        }
        var position = (int)reader.BytesConsumed;
        var container = document.RootElement;
        string property;
        if (Find(ref reader, Section, out _, out _))
        {
            container = container.GetProperty(Section);
            position = (int)reader.BytesConsumed;
            if (Find(ref reader, "kitopia", out var key, out var previous))
            {
                var start = (int)reader.TokenStartIndex;
                reader.Skip();
                var end = (int)reader.BytesConsumed;
                if (value != null) return Encoding.UTF8.GetString(json.AsSpan(0, start)) + value + Encoding.UTF8.GetString(json.AsSpan(end));

                // Remove one separator, keeping adjacent JSONC comments even when they contain commas.
                var before = previous == position
                    ? Encoding.UTF8.GetString(json.AsSpan(0, key))
                    : Encoding.UTF8.GetString(json.AsSpan(0, previous)) + WithoutSeparator(Encoding.UTF8.GetString(json.AsSpan(previous, key - previous)));
                var after = Encoding.UTF8.GetString(json.AsSpan(end));
                if (previous == position) after = WithoutSeparator(after);
                var result = before + after;
                using var check = ParseJson(result);
                return result;
            }
            property = $"\"kitopia\": {value}";
        }
        else property = $"\"{Section}\": {{\"kitopia\": {value}}}";
        var comma = container.GetPropertyCount() == 0 ? "" : ",";
        return Encoding.UTF8.GetString(json.AsSpan(0, position)) + property + comma + Encoding.UTF8.GetString(json.AsSpan(position));
    }

    private static string WithoutSeparator(string text)
    {
        var rest = text.AsSpan().TrimStart();
        while (rest.StartsWith("//") || rest.StartsWith("/*"))
        {
            var end = rest[1] == '/' ? rest.IndexOfAny('\r', '\n') : rest.IndexOf("*/") + 2;
            if (end < 1) throw new JsonException();
            rest = rest[end..].TrimStart();
        }
        return rest.StartsWith(",") ? text.Remove(text.Length - rest.Length, 1) : text;
    }

    private static string TomlBlock(string url, string header, string newline) =>
        "[mcp_servers.kitopia]" + newline + $"url = \"{url}\"" + newline + $"http_headers = {{ Authorization = \"{header}\" }}";

    private static (int Start, int Length)? FindTomlEntry(string text)
    {
        var root = TomlSerializer.Deserialize<TomlTable>(text)!;
        if (root.TryGetValue("mcp_servers", out var servers) && servers is not TomlTable)
            throw new InvalidDataException();
        if (servers is TomlTable table && table.TryGetValue("kitopia", out var server))
        {
            if (server is not TomlTable { Count: 2 } existing || !existing.TryGetValue("url", out var url) ||
                !existing.TryGetValue("http_headers", out var headers) || headers is not TomlTable { Count: 1 } map ||
                !map.TryGetValue("Authorization", out var header) || !IsLocalEntry(url as string, header as string))
                throw new InvalidDataException();
            var previous = TomlBlock((string)url, (string)header, text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n");
            var start = SyntaxParser.ParseStrict(text).Tables.SingleOrDefault(t => t.Name?.ToString() == "mcp_servers.kitopia")?.OpenBracket?.Span.Offset;
            if (start == null || !text.AsSpan(start.Value).StartsWith(previous, StringComparison.Ordinal))
                throw new InvalidDataException();
            return (start.Value, previous.Length);
        }
        return null;
    }

    private static string MergeToml(string text, string? endpoint, string authorization)
    {
        var entry = FindTomlEntry(text);
        var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        string result;
        if (endpoint == null)
        {
            if (entry is not { } old) return text;
            var end = old.Start + old.Length;
            if (text.AsSpan(end).StartsWith(newline, StringComparison.Ordinal)) end += newline.Length;
            var start = old.Start;
            if (start >= newline.Length && text.AsSpan(0, start).EndsWith(newline + newline, StringComparison.Ordinal)) start -= newline.Length;
            result = text[..start] + text[end..];
        }
        else if (entry is { } existing)
            result = text[..existing.Start] + TomlBlock(endpoint, authorization, newline) + text[(existing.Start + existing.Length)..];
        else result = text + (text.Length == 0 ? "" : newline) + TomlBlock(endpoint, authorization, newline) + newline;
        TomlSerializer.Deserialize<TomlTable>(result);
        return result;
    }
}
