using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using KitopiaEx.CustomScenarioMethods;
using PluginCore.CustomScenario.Attribute.Scenario;

namespace KitopiaTest.CustomScenario;

[TestClass]
public sealed class WebNodeTests
{
    private const string Url = "https://example.test/page";

    [TestMethod]
    [DataRow("en-US")]
    [DataRow("zh-CN")]
    public void Nodes_BothLanguages_HaveDescriptionsAndPortLabels(string language)
    {
        using var stream = typeof(WebNodes).Assembly.GetManifestResourceStream($"KitopiaEx.lang.{language}.json");
        Assert.IsNotNull(stream);
        var labels = JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!;
        Type[] types = [typeof(WebNodes), typeof(TextNodes), typeof(DateTimeNodes)];
        var ids = new HashSet<string>();
        foreach (var type in types)
        {
            Assert.IsFalse(string.IsNullOrWhiteSpace(labels[type.GetCustomAttribute<ScenarioMethodCategoryAttribute>()!.Name]));
            foreach (var method in type.GetMethods(BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public))
            {
                var node = method.GetCustomAttribute<ScenarioMethodAttribute>()!;
                if (type != typeof(WebNodes) && node.Id is not ("text.substring" or "time.difference")) continue;
                Assert.IsTrue(ids.Add(node.Id!));
                Assert.IsFalse(string.IsNullOrWhiteSpace(labels[node.Name]));
                Assert.IsFalse(string.IsNullOrWhiteSpace(labels[node.Name + ".description"]));
                if (node.Id == "web.request")
                {
                    foreach (var output in typeof(WebNodes.Response).GetProperties())
                        Assert.IsFalse(string.IsNullOrWhiteSpace(labels[node.GetParameterName(output.Name)]));
                }
                else Assert.IsFalse(string.IsNullOrWhiteSpace(labels[node.GetParameterName("return")]));
                foreach (var parameter in method.GetParameters())
                {
                    Assert.IsFalse(string.IsNullOrWhiteSpace(labels[node.GetParameterName(parameter.Name)]));
                    if (parameter.ParameterType != typeof(CancellationToken)) Assert.IsTrue(parameter.IsDefined(typeof(SelfInput)));
                }
            }
        }
        CollectionAssert.AreEquivalent(new[] { "web.read-text", "web.download-new", "web.request", "text.substring", "time.difference" }, ids.ToArray());
    }

    [TestMethod]
    public async Task Request_JsonPost_SendsPerRequestHeadersAndReturnsHttpErrorBody()
    {
        using var client = new HttpClient(new Handler(request =>
        {
            Assert.AreEqual(HttpMethod.Post, request.Method);
            Assert.AreEqual("one", request.Headers.GetValues("X-Test").Single());
            Assert.AreEqual("application/json", request.Content!.Headers.ContentType!.MediaType);
            using var reader = new StreamReader(request.Content.ReadAsStream());
            Assert.AreEqual("[42]", reader.ReadToEnd());
            return new HttpResponseMessage(HttpStatusCode.Conflict) { Content = new StringContent("conflict") };
        }));
        var web = new WebNodes(client);
        var response = await web.Request(Url, "post", """{"X-Test":"one"}""", "[42]");
        Assert.AreEqual(new WebNodes.Response("conflict", 409), response);
        Assert.IsFalse(client.DefaultRequestHeaders.Contains("X-Test"));
        await Assert.ThrowsAsync<ArgumentException>(() => web.Request(Url, "CONNECT"));
        await Assert.ThrowsAsync<ArgumentException>(() => web.Request(Url, headers: """{"Host":"other"}"""));
        await Assert.ThrowsAsync<OperationCanceledException>(() => web.Request(Url, ct: new CancellationToken(true)));
    }

    [TestMethod]
    public async Task ReadText_EncodedResponse_ReturnsRawTextAndReusesClient()
    {
        const string html = "<p>\u6587\u672c</p>";
        using var client = new HttpClient(new Handler(request =>
        {
            Assert.AreEqual(HttpMethod.Get, request.Method);
            Assert.AreEqual(new Uri(Url), request.RequestUri);
            return new HttpResponseMessage { Content = new StringContent(html, Encoding.Unicode, "text/html") };
        }));
        var nodes = new WebNodes(client);
        Assert.AreEqual(html, await nodes.ReadText(Url));
        Assert.AreEqual(html, await nodes.ReadText(Url));
    }

    [TestMethod]
    public async Task Web_InvalidOrCancelledInput_DoesNotSendRequests()
    {
        using var client = new HttpClient(new Handler(_ => throw new AssertFailedException("Unexpected request")));
        var nodes = new WebNodes(client);
        foreach (var url in new[] { "relative", "file:///tmp/file", "ftp://example.test/", "https://user@example.test/" })
            await Assert.ThrowsExactlyAsync<ArgumentException>(() => nodes.ReadText(url));
        var cancelled = new CancellationToken(true);
        await Assert.ThrowsAsync<OperationCanceledException>(() => nodes.ReadText(Url, cancelled));
        await Assert.ThrowsAsync<OperationCanceledException>(() => nodes.Download(Url, ct: cancelled));
    }

    [TestMethod]
    public async Task ReadText_ErrorStatusOrUnknownLengthOverLimit_RejectsResponse()
    {
        using var client = new HttpClient(new Handler(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/missing") return new HttpResponseMessage(HttpStatusCode.NotFound);
            var content = new StreamContent(new MemoryStream(new byte[4 * 1024 * 1024 + 1]));
            content.Headers.ContentLength = null;
            return new HttpResponseMessage { Content = content };
        }));
        var nodes = new WebNodes(client);
        await Assert.ThrowsAsync<HttpRequestException>(() => nodes.ReadText(Url + "/../missing"));
        await Assert.ThrowsAsync<InvalidDataException>(() => nodes.ReadText(Url));
    }

    [TestMethod]
    public async Task Download_NewOrCompetingDestination_NeverOverwritesFiles()
    {
        var directory = Directory.CreateTempSubdirectory("KitopiaWeb-");
        try
        {
            var path = Path.Combine(directory.FullName, "download.bin");
            byte[] bytes = [0, 42, 255];
            using var client = new HttpClient(new Handler(request =>
            {
                if (request.RequestUri!.Query == "?race") File.WriteAllText(path, "other");
                return new HttpResponseMessage { Content = new ByteArrayContent(bytes) };
            }));
            var nodes = new WebNodes(client);
            Assert.AreEqual(path, await nodes.Download(Url, path));
            await Assert.ThrowsAsync<IOException>(() => nodes.Download(Url, path));
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(path));
            File.Delete(path);
            await Assert.ThrowsAsync<IOException>(() => nodes.Download(Url + "?race", path));
            Assert.AreEqual("other", File.ReadAllText(path));
            CollectionAssert.AreEqual(new[] { path }, Directory.GetFiles(directory.FullName));
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [TestMethod]
    public async Task Download_OversizedTruncatedOrCancelled_LeavesNoFiles()
    {
        var directory = Directory.CreateTempSubdirectory("KitopiaWeb-");
        try
        {
            var path = Path.Combine(directory.FullName, "download.bin");
            using var cancellation = new CancellationTokenSource();
            using var client = new HttpClient(new Handler(request =>
            {
                if (request.RequestUri!.Query == "?cancel")
                    return new HttpResponseMessage { Content = new StreamContent(new CancelAfterFirstChunk(cancellation)) };
                var content = new ByteArrayContent([1, 2, 3]);
                content.Headers.ContentLength = request.RequestUri.Query == "?large" ? 256 * 1024 * 1024 + 1 : 4;
                return new HttpResponseMessage { Content = content };
            }));
            var nodes = new WebNodes(client);
            await Assert.ThrowsAsync<InvalidDataException>(() => nodes.Download(Url + "?large", path));
            await Assert.ThrowsAsync<InvalidDataException>(() => nodes.Download(Url, path));
            await Assert.ThrowsAsync<OperationCanceledException>(() => nodes.Download(Url + "?cancel", path, cancellation.Token));
            Assert.AreEqual(0, directory.GetFileSystemInfos().Length);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [TestMethod]
    public void Substring_CombiningCharactersAndBounds_CountsWholeTextElements()
    {
        var nodes = new TextNodes();
        const string text = "Ae\u0301\U00020000B";
        Assert.AreEqual("e\u0301\U00020000", nodes.Substring(text, 1, 2));
        Assert.AreEqual("B", nodes.Substring(text, 3));
        Assert.AreEqual("B", nodes.Substring(text, 3, int.MaxValue));
        Assert.AreEqual("", nodes.Substring(text, 10));
        Assert.AreEqual("", nodes.Substring(text, 0, 0));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => nodes.Substring(text, -1));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => nodes.Substring(text, 0, -2));
    }

    [TestMethod]
    public void Difference_OffsetsAndFractionalSeconds_ReturnsSignedDuration()
    {
        var nodes = new DateTimeNodes();
        const string start = "2024-03-01T08:00:00+08:00";
        const string end = "2024-02-29T23:59:58.500Z";
        Assert.AreEqual(-1.5, nodes.Difference(start, end));
        Assert.AreEqual(1.5, nodes.Difference(end, start));
        Assert.ThrowsExactly<FormatException>(() => nodes.Difference("invalid", end));
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(send(request));
    }

    private sealed class CancelAfterFirstChunk(CancellationTokenSource cancellation) : MemoryStream(new byte[128 * 1024])
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position > 0) cancellation.Cancel();
            return base.ReadAsync(buffer, cancellationToken);
        }
    }
}
