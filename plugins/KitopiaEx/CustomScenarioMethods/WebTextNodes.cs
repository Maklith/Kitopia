using System;
using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using PluginCore.CustomScenario.Attribute.Scenario;
using PluginCore.Localization;

namespace KitopiaEx.CustomScenarioMethods;

[ScenarioMethodCategory("lang.kitopiaex.web.category")]
public sealed class WebTextNodes
{
    [ScenarioMethod("lang.kitopiaex.web.query", "url=lang.kitopiaex.web.url", "parameters=lang.kitopiaex.web.parameters",
        "ct=lang.kitopiaex.utility.cancellation", "return=lang.kitopiaex.web.url", Id = "web.build-url")]
    public static string BuildUrl([SelfInput, Required] string url = "", [SelfInput] string parameters = "{}",
        CancellationToken ct = default)
    {
        var uri = WebNodes.ValidateUrl(url, ct);
        using var document = JsonDocument.Parse(parameters);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new JsonException(Lang.Get("lang.kitopiaex.utility.object_required"));
        var result = new StringBuilder(uri.GetLeftPart(UriPartial.Query));
        var separator = uri.Query.Length == 0 ? "?" : uri.Query.EndsWith('&') || uri.Query == "?" ? "" : "&";
        foreach (var field in document.RootElement.EnumerateObject())
        {
            ct.ThrowIfCancellationRequested();
            var key = Uri.EscapeDataString(field.Name);
            if (field.Value.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in field.Value.EnumerateArray()) Append(key, item);
            }
            else Append(key, field.Value);
        }
        return result.Append(uri.Fragment).ToString();

        void Append(string key, JsonElement value)
        {
            ct.ThrowIfCancellationRequested();
            var text = value.ValueKind switch
            {
                JsonValueKind.Array or JsonValueKind.Object => throw new JsonException(Lang.Get("lang.kitopiaex.web.query_scalar")),
                JsonValueKind.String => value.GetString()!,
                JsonValueKind.Null => "",
                _ => value.GetRawText()
            };
            result.Append(separator).Append(key).Append('=').Append(Uri.EscapeDataString(text));
            separator = "&";
        }
    }

    [ScenarioMethod("lang.kitopiaex.web.extract_html", "html=lang.kitopiaex.web.html",
        "ct=lang.kitopiaex.utility.cancellation", "return=lang.kitopiaex.text", Id = "web.html-text")]
    public static string HtmlText([SelfInput] string html = "", CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var text = new StringBuilder();
        var space = false;
        var rest = html.AsSpan();
        while (!rest.IsEmpty)
        {
            ct.ThrowIfCancellationRequested();
            if (rest.StartsWith("<!--"))
            {
                var end = rest[4..].IndexOf("-->");
                if (end < 0) break;
                rest = rest[(end + 7)..];
                continue;
            }
            if (rest.Length < 2 || rest[0] != '<' || !(char.IsAsciiLetter(rest[1]) || rest[1] is '/' or '!' or '?'))
            {
                var end = rest[1..].IndexOf('<');
                var length = end < 0 ? rest.Length : end + 1;
                foreach (var c in WebUtility.HtmlDecode(rest[..length].ToString()))
                {
                    if (char.IsWhiteSpace(c)) space = true;
                    else
                    {
                        if (space && text.Length > 0) text.Append(' ');
                        text.Append(c);
                        space = false;
                    }
                }
                rest = rest[length..];
                continue;
            }

            var closing = rest[1] == '/';
            var start = closing ? 2 : 1;
            var i = start;
            while (i < rest.Length && !char.IsWhiteSpace(rest[i]) && rest[i] is not ('>' or '/')) i++;
            var name = rest[start..i].ToString().ToLowerInvariant();
            // A quoted attribute can contain '>'; raw script/style content can contain arbitrary '<'.
            var quote = '\0';
            for (; i < rest.Length; i++)
            {
                if (quote != '\0')
                {
                    if (rest[i] == quote) quote = '\0';
                }
                else if (rest[i] is '\'' or '"') quote = rest[i];
                else if (rest[i] == '>') break;
            }
            if (i == rest.Length) break;
            rest = rest[(i + 1)..];
            if (!closing && name is "script" or "style")
            {
                var terminator = "</" + name;
                while (true)
                {
                    var end = rest.IndexOf(terminator, StringComparison.OrdinalIgnoreCase);
                    if (end < 0) return text.ToString();
                    rest = rest[end..];
                    if (rest.Length == terminator.Length || rest[terminator.Length] is '>' or '/' || char.IsWhiteSpace(rest[terminator.Length])) break;
                    rest = rest[terminator.Length..];
                }
            }
            if (name is "br" or "hr" or "p" or "div" or "li" or "ol" or "ul" or "td" or "th" or "tr" or "table" or
                "h1" or "h2" or "h3" or "h4" or "h5" or "h6" or "section" or "article" or "header" or "footer" or
                "pre" or "blockquote" or "title" or "body") space = true;
        }
        return text.ToString();
    }
}
