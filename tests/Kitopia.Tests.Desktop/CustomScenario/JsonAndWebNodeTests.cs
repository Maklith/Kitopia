using System.ComponentModel;
using System.Net;
using System.Reflection;
using System.Text.Json;
using KitopiaEx.CustomScenarioMethods;
using Microsoft.Extensions.DependencyInjection;
using PluginCore.CustomScenario.Attribute.Scenario;
using PluginEntry = KitopiaEx.KitopiaEx;

namespace KitopiaTest.CustomScenario;

[TestClass]
[DoNotParallelize]
public sealed class JsonAndWebNodeTests
{
    private const string Url = "https://example.test/api";

    [TestMethod]
    [DataRow("zh-CN")]
    [DataRow("en-US")]
    public void StaticNodes_BothLanguages_ExposeUniqueIdsAndLocalizedPorts(string culture)
    {
        using var stream = typeof(WebNodes).Assembly.GetManifestResourceStream($"KitopiaEx.lang.{culture}.json");
        Assert.IsNotNull(stream);
        var labels = JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!;
        var ids = new HashSet<string>();
        foreach (var type in new[] { typeof(AdditionalJsonNodes), typeof(WebTextNodes), typeof(WebNodes) })
        {
            Assert.IsTrue(type.IsPublic && !type.IsAbstract);
            Check(type.GetCustomAttribute<ScenarioMethodCategoryAttribute>()!.Name);
            foreach (var method in type.GetMethods(BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.Static))
            {
                var node = method.GetCustomAttribute<ScenarioMethodAttribute>()!;
                Assert.IsTrue(ids.Add(node.Id!));
                Check(node.Name);
                Check(node.Name + ".description");
                Assert.AreEqual(typeof(CancellationToken), method.GetParameters()[^1].ParameterType);
                foreach (var parameter in method.GetParameters())
                {
                    Check(node.GetParameterName(parameter.Name));
                    if (parameter.HasDefaultValue && parameter.ParameterType != typeof(CancellationToken))
                        Assert.IsTrue(parameter.IsDefined(typeof(SelfInput)));
                }
                if (method.ReturnType == typeof(Task<WebNodes.DetailedResponse>))
                {
                    foreach (var property in typeof(WebNodes.DetailedResponse).GetProperties())
                    {
                        Assert.IsTrue(property.IsDefined(typeof(AutoUnboxProperty)));
                        Check(node.GetParameterName(property.Name));
                    }
                }
                else Check(node.GetParameterName("return"));
            }
        }
        CollectionAssert.AreEquivalent(new[] { "json.is-valid", "json.path-values", "json.set-path", "dictionary.keys",
            "dictionary.values", "dictionary.contains-key", "dictionary.remove", "dictionary.merge", "web.request-with-headers",
            "web.upload-file", "web.build-url", "web.html-text" }, ids.ToArray());
        Assert.IsTrue(typeof(WebNodes.DetailedResponse).GetProperty("Headers")!
            .GetCustomAttribute<PasswordPropertyTextAttribute>()!.Password);

        void Check(string key) => Assert.IsFalse(string.IsNullOrWhiteSpace(labels[key]), key);
    }

    [TestMethod]
    public void Json_ValidationAndMultipleMatches_PreserveTypesOrderAndDateText()
    {
        foreach (var value in new[] { "null", "42", "\"a\"", "[true]", "{}" }) Assert.IsTrue(AdditionalJsonNodes.IsValid(value));
        foreach (var value in new[] { "", "[1,]", "{}{}", "/*x*/42", "{a:1}" }) Assert.IsFalse(AdditionalJsonNodes.IsValid(value));
        const string json = """{"items":["2025-06-01T00:00:00.100Z",null,true,42,{"a":2}]}""";
        CollectionAssert.AreEqual(new[] { "2025-06-01T00:00:00.100Z", "null", "true", "42", """{"a":2}""" },
            AdditionalJsonNodes.PathValues(json).ToArray());
        Assert.IsEmpty(AdditionalJsonNodes.PathValues(json, "$.items[*].missing"));
        Assert.Throws<ArgumentException>(() => AdditionalJsonNodes.PathValues(json, " "));
        Assert.Throws<OperationCanceledException>(() => AdditionalJsonNodes.PathValues(json, ct: new CancellationToken(true)));
    }

    [TestMethod]
    public void SetPath_NestedObjectsAndArrays_CreatesAppendsAndRejectsAmbiguousWrites()
    {
        var first = AdditionalJsonNodes.SetPath("{}", "$.items[0].name", "42");
        var next = AdditionalJsonNodes.SetPath(first, "$.items[1]", """{"name":42}""", true);
        var final = AdditionalJsonNodes.SetPath(next, "$.items[1].name", "null", true);
        Assert.AreEqual("""{"items":[{"name":"42"}]}""", first);
        Assert.AreEqual("""{"items":[{"name":"42"},{"name":42}]}""", next);
        Assert.AreEqual("""{"items":[{"name":"42"},{"name":null}]}""", final);
        Assert.AreEqual("[true]", AdditionalJsonNodes.SetPath("[]", "$[0]", "true", true));
        Assert.AreEqual("null", AdditionalJsonNodes.SetPath(next, "$", "null", true));
        foreach (var path in new[] { "", "items", "$..name", "$.items[*]", "$.items[-1]", "$.items[2]", "$.items[0].name.x" })
            Assert.Throws<ArgumentException>(() => AdditionalJsonNodes.SetPath(first, path));
        Assert.Throws<JsonException>(() => AdditionalJsonNodes.SetPath("{}", "$.v", "bad", true));
    }

    [TestMethod]
    public void Dictionary_NullAndTypedValues_PreserveComparerOrderAndSourceBranches()
    {
        var source = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["A"] = "old", ["empty"] = null };
        var files = new[] { "a", "b" };
        var overlay = new Dictionary<string, object?> { ["a"] = true, ["files"] = files };
        var merged = AdditionalJsonNodes.Merge(source, overlay);
        Assert.AreEqual("old", source["A"]);
        Assert.AreEqual(2, source.Count);
        Assert.IsTrue(AdditionalJsonNodes.ContainsKey(merged, "EMPTY"));
        CollectionAssert.AreEqual(new[] { "A", "empty", "files" }, AdditionalJsonNodes.Keys(merged).ToArray());
        CollectionAssert.AreEqual(new[] { "true", "null", """["a","b"]""" }, AdditionalJsonNodes.Values(merged).ToArray());
        var removed = AdditionalJsonNodes.Remove(merged, "a");
        Assert.IsFalse(AdditionalJsonNodes.ContainsKey(removed, "A"));
        Assert.IsTrue(AdditionalJsonNodes.ContainsKey(merged, "A"));
        Assert.AreSame(files, removed["FILES"]);
        Assert.AreEqual(2, AdditionalJsonNodes.Remove(removed, "missing").Count);
    }

    [TestMethod]
    public void WebText_EncodingAndHtmlExtraction_KeepFragmentAndSkipNonTextContent()
    {
        Assert.AreEqual(Url + "?x=1&q%20%26=%E4%B8%AD%2B%23&tag=1&tag=true&empty=#section",
            WebTextNodes.BuildUrl(Url + "?x=1#section", """{"q &":"中+#","tag":[1,true],"empty":null}"""));
        Assert.AreEqual(Url + "?a=b", WebTextNodes.BuildUrl(Url, """{"a":"b"}"""));
        Assert.Throws<JsonException>(() => WebTextNodes.BuildUrl(Url, """{"bad":{}}"""));
        Assert.Throws<ArgumentException>(() => WebTextNodes.BuildUrl("https://name@example.test"));
        const string html = """<STYLE>p { color: red }</STYLE><p title="1>0">A&amp;<b>B</b></p><!-- > --><script>if (1 < 2) x='</scripted>';</SCRIPT><div>C<br>D&nbsp; &lt;b&gt;</div>""";
        Assert.AreEqual("A&B C D <b>", WebTextNodes.HtmlText(html));
        Assert.AreEqual("1 < 2", WebTextNodes.HtmlText("1 < 2<script>unclosed"));
        Assert.Throws<OperationCanceledException>(() => WebTextNodes.HtmlText(html, new CancellationToken(true)));
    }

    [TestMethod]
    public async Task RequestWithHeaders_RedirectAndRepeatedHeaders_PreservesSingleResponseAndContentHeaders()
    {
        var calls = 0;
        using var client = new HttpClient(new Handler((request, token) =>
        {
            calls++;
            Assert.IsTrue(token.CanBeCanceled);
            Assert.AreEqual(HttpMethod.Patch, request.Method);
            Assert.AreEqual("one", request.Headers.GetValues("X-Test").Single());
            var response = new HttpResponseMessage(HttpStatusCode.Redirect) { Content = new StringContent("redirect") };
            response.Headers.Location = new Uri(Url + "/next");
            response.Headers.Add("Set-Cookie", new[] { "a=1", "b=2" });
            return Task.FromResult(response);
        }));
        using var services = new ServiceCollection().AddSingleton(new WebNodes(client)).BuildServiceProvider();
        var original = PluginEntry.ServiceProvider;
        try
        {
            PluginEntry.ServiceProvider = services;
            var result = await WebNodes.RequestWithHeaders(Url, "PATCH", """{"X-Test":"one"}""", "{}");
            Assert.AreEqual(302, result.StatusCode);
            Assert.AreEqual("redirect", result.Text);
            Assert.AreEqual(Url + "/next", result.Headers["location"]);
            Assert.IsTrue(result.Headers.ContainsKey("CONTENT-TYPE"));
            CollectionAssert.AreEqual(new[] { "a=1", "b=2" }, (string[])result.Headers["set-cookie"]!);
            await Assert.ThrowsAsync<ArgumentException>(() => WebNodes.RequestWithHeaders(Url, headers: """{"Host":"other"}"""));
            await Assert.ThrowsAsync<InvalidDataException>(() => WebNodes.RequestWithHeaders(Url, "POST", body: new string('x', 4194305)));
            await Assert.ThrowsAsync<InvalidDataException>(() => WebNodes.RequestWithHeaders(Url, headers: new string('x', 65537)));
            Assert.AreEqual(1, calls);
        }
        finally { PluginEntry.ServiceProvider = original; }
    }

    [TestMethod]
    public async Task UploadFile_Multipart_SendsOnlyNameAndBytesAndRejectsInvalidInputsBeforeSending()
    {
        var directory = Directory.CreateTempSubdirectory();
        var path = Path.Combine(directory.FullName, "test.bin");
        byte[] bytes = [0, 255, 42];
        var calls = 0;
        using var client = new HttpClient(new Handler(async (request, token) =>
        {
            calls++;
            Assert.AreEqual(HttpMethod.Post, request.Method);
            Assert.AreEqual("one", request.Headers.GetValues("X-Test").Single());
            var form = (MultipartFormDataContent)request.Content!;
            Assert.AreEqual("multipart/form-data", form.Headers.ContentType!.MediaType);
            var part = form.Single();
            Assert.AreEqual("document", part.Headers.ContentDisposition!.Name!.Trim('"'));
            Assert.AreEqual("test.bin", part.Headers.ContentDisposition.FileName!.Trim('"'));
            CollectionAssert.AreEqual(bytes, await part.ReadAsByteArrayAsync(token));
            return new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("ok") };
        }));
        using var services = new ServiceCollection().AddSingleton(new WebNodes(client)).BuildServiceProvider();
        var original = PluginEntry.ServiceProvider;
        try
        {
            PluginEntry.ServiceProvider = services;
            await File.WriteAllBytesAsync(path, bytes);
            var response = await WebNodes.UploadFile(Url, path, "document", """{"X-Test":"one"}""");
            Assert.AreEqual(201, response.StatusCode);
            Assert.AreEqual("ok", response.Text);
            await Assert.ThrowsAsync<OperationCanceledException>(() => WebNodes.UploadFile(Url, path, ct: new CancellationToken(true)));
            await Assert.ThrowsAsync<ArgumentException>(() => WebNodes.UploadFile(Url, path, "a\r\nb"));
            await Assert.ThrowsAsync<ArgumentException>(() => WebNodes.UploadFile("file:///tmp/out", path));
            using (var file = File.OpenWrite(path)) file.SetLength(16 * 1024 * 1024 + 1);
            await Assert.ThrowsAsync<InvalidDataException>(() => WebNodes.UploadFile(Url, path));
            Assert.AreEqual(1, calls);
        }
        finally
        {
            PluginEntry.ServiceProvider = original;
            directory.Delete(true);
        }
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }
}
