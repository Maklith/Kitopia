using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Octokit;
using Octokit.Internal;

internal sealed class OfflineGitHub : HttpMessageHandler
{
    internal const string Commit = "0123456789abcdef0123456789abcdef01234567";
    internal const string Version = "1.7.3-rc.1";
    internal const string Notes = "Kitopia 更新\r\n";
    internal JsonObject? Release { get; set; }
    internal List<JsonObject> Assets { get; } = [];
    internal bool TagExists { get; set; }
    internal string TagCommit { get; set; } = Commit;
    internal bool IncompleteUpload { get; set; }
    internal bool FailPublication { get; set; }
    internal int CreateCount { get; private set; }
    internal int PublishCount { get; private set; }
    private bool _readAssets;

    internal Task<GitHubDraftRelease> CreateAsync(string version = Version, string commit = Commit)
    {
        var client = new GitHubClient(new Connection(new ProductHeaderValue("KitopiaTests"),
            new HttpClientAdapter(() => this)));
        return GitHubDraftRelease.CreateAsync(client, version, commit, _ => Task.FromResult(Notes));
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        const string path = "/repos/Maklith/Kitopia/";
        var uri = request.RequestUri!;
        static HttpResponseMessage Json(object value, HttpStatusCode code = HttpStatusCode.OK) =>
            new(code) { Content = JsonContent.Create(value) };
        switch (request.Method.Method, uri.AbsolutePath)
        {
            case ("GET", path + "tags"):
                var name = Release?["tag_name"]?.GetValue<string>() ?? Version;
                return Json(TagExists ? new[] { new { name, commit = new { sha = TagCommit } } } : []);
            case ("GET", path + "releases"):
                return Json(Release is null ? Array.Empty<JsonObject>() : [Release]);
            case ("POST", path + "releases"):
                CreateCount++;
                Release = JsonNode.Parse(await request.Content!.ReadAsStringAsync(token))!.AsObject();
                Assert.IsTrue(Release["draft"]!.GetValue<bool>());
                Assert.AreEqual(Commit, Release["target_commitish"]!.GetValue<string>());
                Assert.AreEqual(Notes, Release["body"]!.GetValue<string>());
                Release["id"] = 42;
                Release["upload_url"] = $"https://uploads.github.com{path}releases/42/assets{{?name,label}}";
                return Json(Release, HttpStatusCode.Created);
            case ("POST", path + "releases/42/assets"):
                Assert.IsTrue(Release!["draft"]!.GetValue<bool>());
                var bytes = await request.Content!.ReadAsByteArrayAsync(token);
                var asset = new JsonObject
                {
                    ["id"] = Assets.Count + 1,
                    ["name"] = System.Web.HttpUtility.ParseQueryString(uri.Query)["name"],
                    ["size"] = bytes.Length,
                    ["state"] = IncompleteUpload ? "starter" : "uploaded",
                    ["digest"] = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes))
                };
                Assets.Add(asset);
                return Json(asset, HttpStatusCode.Created);
            case ("GET", path + "releases/42/assets"):
                _readAssets = true;
                return Json(Assets);
            case ("PATCH", path + "releases/42"):
                PublishCount++;
                Assert.IsTrue(_readAssets);
                Assert.AreEqual(9, Assets.Count);
                Assert.IsFalse(TagExists);
                var update = JsonNode.Parse(await request.Content!.ReadAsStringAsync(token))!;
                Assert.IsFalse(update["draft"]!.GetValue<bool>());
                Assert.AreEqual(Commit, update["target_commitish"]!.GetValue<string>());
                Assert.AreEqual(Release!["tag_name"]!.GetValue<string>(), update["tag_name"]!.GetValue<string>());
                Assert.AreEqual(Release["prerelease"]!.GetValue<bool>(), update["prerelease"]!.GetValue<bool>());
                if (FailPublication)
                    return Json(new { message = "Publication rejected" }, HttpStatusCode.BadRequest);
                TagExists = true;
                Release["draft"] = false;
                return Json(Release);
            default:
                throw new AssertFailedException($"Unexpected GitHub request {request.Method} {uri}");
        }
    }
}
