using System.Net;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Features.PluginHost.Services;
using Kitopia.Desktop.Features.Services.Plugin;
using Kitopia.Desktop.Features.Utils;
using PluginCore;
using PluginCore.CustomScenario;
using PluginCore.Notifications;
using Scenario = Kitopia.Desktop.Features.CustomScenario.CustomScenario;
using System.Reflection;
using Kitopia.Desktop.Features.CustomScenario.Services;
using Kitopia.Desktop.Features.CustomScenario.ViewModels.TaskEditor;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Services;
using System.Net.Http.Headers;
using System.Net.ServerSentEvents;
using System.Net.Sockets;
using ModelContextProtocol.Client;
using System.Text;
using System.Text.Json;
using Avalonia.Headless;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Kitopia.Desktop.Features.Mcp;
using Kitopia.Desktop.Mcp;
using Kitopia.Desktop.Controls;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Feature.Localization;
using KitopiaTest.CustomScenario;

namespace KitopiaTest.Services;

[TestClass]
[DoNotParallelize]
public sealed class McpTransportTests
{
    private const string Token = "test-only-loopback-token";
    private const string ListTools = """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""";

    [TestMethod]
    public void DesktopRuntimeConfig_DoesNotRequireAspNetCore()
    {
        var path = Path.ChangeExtension(typeof(McpServerHost).Assembly.Location, ".runtimeconfig.json");
        using var config = JsonDocument.Parse(File.ReadAllText(path));
        var options = config.RootElement.GetProperty("runtimeOptions");
        var frameworks = options.TryGetProperty("frameworks", out var list)
            ? list.EnumerateArray().ToArray() : [options.GetProperty("framework")];
        Assert.IsFalse(frameworks.Any(f => f.GetProperty("name").GetString() == "Microsoft.AspNetCore.App"));
    }

    [TestMethod]
    public Task OfficialClient_StreamableHttp_InitializesAndListsTools() => WithTransportAsync(async (client, _) =>
    {
        client.DefaultRequestHeaders.Accept.Clear();
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(client.BaseAddress!, "/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = $"Bearer {Token}" }
        }, client, ownsHttpClient: false);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var mcp = await McpClient.CreateAsync(transport, cancellationToken: timeout.Token);
        var tools = await mcp.ListToolsAsync(cancellationToken: timeout.Token);
        Assert.AreEqual(7, tools.Count);
        Assert.IsTrue(tools.Any(t => t.Name == "scenario_edit"));
    });

    [TestMethod]
    public Task Post_ChunkedNotification_AcceptsWithoutSse() => WithTransportAsync(async (client, _) =>
    {
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        client.DefaultRequestHeaders.TransferEncodingChunked = true;
        const string initialized = """{"jsonrpc":"2.0","method":"notifications/initialized"}""";
        using var response = await client.PostAsync("/mcp", new StringContent(initialized, Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode);
        Assert.AreEqual(0, (await response.Content.ReadAsByteArrayAsync()).Length);
    });

    [TestMethod]
    public Task Post_InvalidOrOversizeBodyAndUnsupportedVersion_RejectsBeforeDispatch() => WithTransportAsync(async (client, _) =>
    {
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        using var malformed = await client.PostAsync("/mcp", new StringContent("{", Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.BadRequest, malformed.StatusCode);
        using var obsolete = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent(ListTools, Encoding.UTF8, "application/json")
        };
        obsolete.Headers.Add("MCP-Protocol-Version", "invalid");
        using var rejected = await client.SendAsync(obsolete);
        Assert.AreEqual(HttpStatusCode.BadRequest, rejected.StatusCode);
        foreach (var chunked in new[] { false, true })
        {
            client.DefaultRequestHeaders.TransferEncodingChunked = chunked;
            var body = ListTools.PadRight(256 * 1024 + 1);
            using var large = await client.PostAsync("/mcp", new StringContent(body, Encoding.UTF8, "application/json"));
            Assert.AreEqual(HttpStatusCode.RequestEntityTooLarge, large.StatusCode);
        }
    });

    [TestMethod]
    public async Task Stop_DuringPartialRequest_ReleasesPortWithoutWaitingForClient()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        using var tools = new ScenarioTools(services);
        using var connection = new TcpClient();
        var server = new McpHttpServer(tools, 0, Token);
        try
        {
            await connection.ConnectAsync(server.EndPoint);
            await connection.GetStream().WriteAsync("POST /mcp HTTP/1.1\r\n"u8.ToArray());
        }
        finally
        {
            await server.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
        }
        await using var restarted = new McpHttpServer(tools, server.EndPoint.Port, Token);
        Assert.AreEqual(server.EndPoint, restarted.EndPoint);
    }

    private sealed class PendingApproval : IPromptService
    {
        public TaskCompletionSource<CancellationToken> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<bool> ConfirmAsync(Window owner, ConfirmationRequest request,
            CancellationToken cancellationToken = default)
        {
            Started.SetResult(cancellationToken);
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return false;
        }

        public Task<string?> SelectOptionAsync(Window owner, SelectionPromptRequest request,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task ShowDialogAsync(Window owner, NoticeDialogRequest request,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task PendingApproval_DisconnectOrShutdown_CancelsAndAllowsRestart(bool disconnect)
    {
        await HeadlessTest.RunAsync(async () =>
        {
            using var lifetime = (ClassicDesktopStyleApplicationLifetime)Application.Current!.ApplicationLifetime!;
            var owner = lifetime.MainWindow = new Window();
            var previous = ServiceManager.Services;
            var configs = ConfigManger.Configs;
            var config = TestConfig();
            var prompt = new PendingApproval();
            using var services = new ServiceCollection().AddSingleton<IPromptService>(prompt).BuildServiceProvider();
            using var tools = new ScenarioTools(services);
            using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, MaxResponseDrainSize = 0 });
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var server = new McpHttpServer(tools, 0, Token);
            try
            {
                ServiceManager.Services = services;
                ConfigManger.Configs = new() { [config.Name] = config };
                owner.Show();
                HttpResponseMessage? response = null;
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Post, $"http://{server.EndPoint}/mcp");
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
                    request.Headers.Accept.ParseAdd("application/json, text/event-stream");
                    const string body = """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"scenario_list","arguments":{}}}""";
                    request.Content = new StringContent(body, Encoding.UTF8, "application/json");
                    response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
                    var cancellation = await prompt.Started.Task.WaitAsync(deadline.Token);
                    if (disconnect)
                    {
                        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        using var registration = cancellation.Register(() => cancelled.TrySetResult());
                        response.Dispose();
                        await cancelled.Task.WaitAsync(deadline.Token);
                    }
                }
                finally
                {
                    await server.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
                    response?.Dispose();
                }
                Assert.IsTrue((await prompt.Started.Task).IsCancellationRequested);
                await using var restarted = new McpHttpServer(tools, server.EndPoint.Port, Token);
                return true;
            }
            finally
            {
                owner.Close();
                ConfigManger.Configs = configs;
                ServiceManager.Services = previous;
            }
        }, HeadlessTest.Profile.Approval);
    }

    [TestMethod]
    public Task ListTools_Authorized_ListsSevenToolsWithoutSession() => WithTransportAsync(async (client, clock) =>
    {
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        client.DefaultRequestHeaders.Add("Origin", client.BaseAddress!.GetLeftPart(UriPartial.Authority));
        using var response = await client.PostAsync("/mcp", new StringContent(ListTools, Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        Assert.IsFalse(response.Headers.Contains("Mcp-Session-Id"));

        await using var stream = await response.Content.ReadAsStreamAsync();
        using var json = JsonDocument.Parse(SseParser.Create(stream).Enumerate().Single().Data);
        Assert.AreEqual(1, json.RootElement.GetProperty("id").GetInt32());
        var tools = json.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray()
            .ToDictionary(tool => tool.GetProperty("name").GetString()!);
        var nodes = tools["scenario_nodes"].GetProperty("description").GetString();
        StringAssert.Contains(nodes, "structuredContent ?? res.content");
        StringAssert.Contains(nodes, "skip trigger lookup");
        var run = tools["scenario_run"];
        StringAssert.Contains(run.GetProperty("description").GetString(), "inspectResult");
        var parameters = run.GetProperty("inputSchema").GetProperty("properties");
        foreach (var parameter in new[] { "breakpoints", "stopId", "frame", "showText", "text", "valueOffset" })
            Assert.IsTrue(parameters.TryGetProperty(parameter, out _), parameter);
        var manage = tools["scenario_manage"];
        StringAssert.Contains(manage.GetProperty("description").GetString(), "omit waitSeconds");
        Assert.AreEqual(40, manage.GetProperty("inputSchema").GetProperty("properties")
            .GetProperty("waitSeconds").GetProperty("default").GetInt32());
        var editGuide = tools["scenario_edit"].GetProperty("description").GetString();
        StringAssert.Contains(editGuide, "without a usable default");
        StringAssert.Contains(editGuide, "Ask the user");
        var edit = tools["scenario_edit"].GetProperty("inputSchema");
        StringAssert.Contains(edit.ToString(), "\"op\"");
        StringAssert.Contains(edit.ToString(), "\"steps\"");
        StringAssert.Contains(edit.ToString(), "\"args\"");
        CollectionAssert.AreEquivalent(new[]
        {
            "scenario_list", "scenario_get", "scenario_nodes", "scenario_edit", "scenario_validate",
            "scenario_manage", "scenario_run"
        }, tools.Keys.ToArray());
    });

    [TestMethod]
    public Task Request_MissingOrWrongBearer_RejectsBeforeRouting() => WithTransportAsync(async (client, _) =>
    {
        foreach (var method in new[] { HttpMethod.Post, HttpMethod.Get, HttpMethod.Delete })
        {
            using var request = new HttpRequestMessage(method, "/mcp");
            using var response = await client.SendAsync(request);
            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode, method.Method);
            Assert.AreEqual("Bearer", response.Headers.WwwAuthenticate.Single().Scheme);
        }

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token.ToUpperInvariant());
        using var wrong = await client.PostAsync("/mcp", new StringContent(ListTools, Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.Unauthorized, wrong.StatusCode);
        using var unknown = await client.GetAsync("/mcp/sse");
        Assert.AreEqual(HttpStatusCode.Unauthorized, unknown.StatusCode);
    });

    [TestMethod]
    public Task Request_AuthenticatedWithForeignHostOrOrigin_IsForbidden() => WithTransportAsync(async (client, _) =>
    {
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        client.DefaultRequestHeaders.Host = $"example.invalid:{client.BaseAddress!.Port}";
        using var foreignHost = await client.PostAsync("/mcp", new StringContent(ListTools, Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.Forbidden, foreignHost.StatusCode);

        client.DefaultRequestHeaders.Host = null;
        foreach (var origin in new[] { "https://example.invalid", "http://127.0.0.1.example.invalid", "null" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
            {
                Content = new StringContent(ListTools, Encoding.UTF8, "application/json")
            };
            request.Headers.Add("Origin", origin);
            using var response = await client.SendAsync(request);
            Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode, origin);
        }
    });

    private sealed class BrokenPreview : ITaskEditorOpenService
    {
        public void Open() => throw new NotSupportedException();
        public void Open(Scenario scenario) => throw new NotSupportedException();
        public bool IsEditing(Scenario scenario, bool modifiedOnly = false) => false;
        public void Preview(string draftId, Func<Scenario> snapshot, bool open) => throw new InvalidOperationException();
        public void ClosePreview(string draftId) { }
    }

    [TestMethod]
    public async Task Overwrite_PreviewFailureReturnsCommittedRevision_PreservesLegacyEntries()
    {
        await HeadlessTest.RunAsync(async () =>
        {
            var previous = ServiceManager.Services;
            var configs = ConfigManger.Configs;
            using var services = new ServiceCollection().AddSingleton<ITaskEditorOpenService, BrokenPreview>()
                .AddSingleton<IPluginManger, PluginMangerService>().AddSingleton<IActionRegistry, ActionRegistry>()
                .BuildServiceProvider();
            using var tools = new ScenarioTools(services);
            using var original = ScenarioGraphEditing.Create();
            original.ActionSurfaces = null;
            original.IsHaveInputValue = true;
            original.InputValue.Add("query", new CustomScenarioValue(typeof(string), ""));
            var path = KitopiaPaths.GetCustomScenarioFilePath(original.Uuid);
            var config = TestConfig();
            config.mcpPermissions["edit"] = config.mcpPermissions["overwrite"] = McpPermission.Allow;
            ServiceManager.Services = services;
            ConfigManger.Configs = new() { [config.Name] = config };
            CustomScenarioManger.CustomScenarios.Add(original);
            try
            {
                var fork = (await tools.Edit(default, [], scenarioId: original.Uuid, dryRun: true)).StructuredContent!.Value;
                var forkId = fork.GetProperty("planId").GetString();
                config.mcpPermissions["edit"] = McpPermission.Deny;
                var denied = await Assert.ThrowsExactlyAsync<ModelContextProtocol.McpException>(() => tools.Edit(default, planId: forkId));
                StringAssert.Contains(denied.Message, "ACCESS_DENIED");
                config.mcpPermissions["edit"] = McpPermission.Allow;
                original.Name = "changed after preflight";
                var stale = await Assert.ThrowsExactlyAsync<ModelContextProtocol.McpException>(() => tools.Edit(default, planId: forkId));
                StringAssert.Contains(stale.Message, "PLAN_STALE");
                var first = (await tools.Edit(default, [], scenarioId: original.Uuid)).StructuredContent!.Value;
                var id = first.GetProperty("draftId").GetString()!;
                StringAssert.Contains(first.GetProperty("warning").GetString()!, "PREVIEW_REFRESH_FAILED");
                var second = (await tools.Edit(default,
                    [new ScenarioOperation("set_metadata", Name: "updated")], id, 1, includeGraph: true)).StructuredContent!.Value;
                Assert.AreEqual(2, second.GetProperty("revision").GetInt32());
                StringAssert.Contains(second.GetProperty("warning").GetString()!, "PREVIEW_REFRESH_FAILED");
                Assert.AreEqual("updated", second.GetProperty("graph").GetProperty("name").GetString());
                var saved = (await tools.Manage("save", id, default, 2)).StructuredContent!.Value;
                Assert.IsTrue(saved.GetProperty("saved").GetBoolean(), saved.ToString());
                using var loaded = JsonSerializer.Deserialize<Scenario>(File.ReadAllText(path), ConfigManger.DefaultOptions)!;
                Assert.AreEqual("updated", loaded.Name);
                Assert.IsNull(loaded.ActionSurfaces);
                Assert.AreEqual(ActionSurface.Search | ActionSurface.Scenario, loaded.Definition.Surfaces);
                using var copy = ScenarioDraft.Copy(loaded);
                Assert.IsEmpty(ScenarioGraphEditing.Validate(copy));

                var another = (await tools.Edit(default, [], scenarioId: original.Uuid)).StructuredContent!.Value;
                var draftId = another.GetProperty("draftId").GetString()!;
                File.AppendAllText(path, " ");
                var external = File.ReadAllText(path);
                var conflict = await Assert.ThrowsExactlyAsync<ModelContextProtocol.McpException>(() =>
                    tools.Manage("save", draftId, default, 1));
                StringAssert.Contains(conflict.Message, "REVISION_CONFLICT");
                Assert.AreEqual(external, File.ReadAllText(path));
                await tools.Manage("discard", draftId, default, 1);
            }
            finally
            {
                CustomScenarioManger.CustomScenarios.Remove(original);
                ConfigManger.Configs = configs;
                ServiceManager.Services = previous;
                File.Delete(path);
            }
            return true;
        });
    }

    public sealed class ApprovalApp : Kitopia.Desktop.App
    {
        public override void RegisterServices()
        {
            ApplicationLifetime = new ClassicDesktopStyleApplicationLifetime { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            base.RegisterServices();
        }

        public override void OnFrameworkInitializationCompleted() { }
    }

    [TestMethod]
    public async Task Save_ResumesOnlyMatchingApprovalAndNeverWritesInBackground()
    {
        await HeadlessTest.RunAsync(async () =>
        {
            using var lifetime = (ClassicDesktopStyleApplicationLifetime)Application.Current!.ApplicationLifetime!;
            var owner = lifetime.MainWindow = new Window
            {
                Width = 480, Height = 460, Content = new Ursa.Controls.OverlayDialogHost { IsAnimationDisabled = true }
            };
            owner.Show();
            Dispatcher.UIThread.RunJobs();
            var previous = ServiceManager.Services;
            var configs = ConfigManger.Configs;
            using var services = new ServiceCollection().AddSingleton<ITaskEditorOpenService, BrokenPreview>()
                .AddSingleton<IPromptService, DesktopPromptService>()
                .AddSingleton<IPluginManger, PluginMangerService>().AddSingleton<IActionRegistry, ActionRegistry>()
                .BuildServiceProvider();
            using var tools = new ScenarioTools(services);
            using var original = ScenarioGraphEditing.Create();
            var path = KitopiaPaths.GetCustomScenarioFilePath(original.Uuid);
            var config = TestConfig();
            config.mcpPermissions["edit"] = McpPermission.Allow;
            ServiceManager.Services = services;
            ConfigManger.Configs = new() { [config.Name] = config };
            CustomScenarioManger.CustomScenarios.Add(original);
            try
            {
                var draft = (await tools.Edit(default, [], scenarioId: original.Uuid)).StructuredContent!.Value;
                var id = draft.GetProperty("draftId").GetString()!;
                async Task<string> Pending(int revision, string? resume = null)
                {
                    var result = (await tools.Manage("save", id, default, revision, approvalId: resume, waitSeconds: 0)).StructuredContent!.Value;
                    Assert.IsFalse(result.GetProperty("saved").GetBoolean());
                    Assert.IsTrue(result.GetProperty("pending").GetBoolean());
                    return result.GetProperty("approvalId").GetString()!;
                }
                ModalPromptContent Prompt()
                {
                    Dispatcher.UIThread.RunJobs();
                    Assert.IsFalse(owner.OwnedWindows.Any(w => w.IsVisible));
                    return owner.GetVisualDescendants().OfType<ModalPromptContent>().Single();
                }
                async Task Respond(bool allow)
                {
                    var text = Lang.Get(allow ? "lang.kitopia.mcp.allow_once" : "lang.kitopia.mcp.deny");
                    var button = Prompt().GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, text));
                    var point = button.TranslatePoint(new Point(10, 10), owner)!.Value;
                    owner.MouseDown(point, MouseButton.Left);
                    owner.MouseUp(point, MouseButton.Left);
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                    Assert.IsFalse(File.Exists(path));
                }
                var key = await Pending(1);
                Assert.AreEqual(key, await Pending(1, key));
                await Assert.ThrowsExactlyAsync<ModelContextProtocol.McpException>(() => tools.Manage("save", id, default, 1, approvalId: "wrong"));
                await Respond(false);
                await Assert.ThrowsExactlyAsync<ModelContextProtocol.McpException>(() => tools.Manage("save", id, default, 1, approvalId: key));
                key = await Pending(1);
                await Respond(true);
                config.mcpPermissions["overwrite"] = McpPermission.Deny;
                await Assert.ThrowsExactlyAsync<ModelContextProtocol.McpException>(() => tools.Manage("save", id, default, 1, approvalId: key));
                config.mcpPermissions.Remove("overwrite");
                key = await Pending(1);
                await tools.Edit(default, [new ScenarioOperation("set_metadata", Name: "approved")], id, 1);
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                Assert.IsFalse(owner.GetVisualDescendants().OfType<ModalPromptContent>().Any());
                await Assert.ThrowsExactlyAsync<ModelContextProtocol.McpException>(() => tools.Manage("save", id, default, 2, approvalId: key));
                key = await Pending(2);
                await Respond(true);
                var saved = (await tools.Manage("save", id, default, 2, approvalId: key)).StructuredContent!.Value;
                Assert.IsTrue(saved.GetProperty("saved").GetBoolean());
                Assert.IsTrue(File.Exists(path));
                await Assert.ThrowsExactlyAsync<ModelContextProtocol.McpException>(() => tools.Manage("save", id, default, 2, approvalId: key));
            }
            finally
            {
                owner.Close();
                CustomScenarioManger.CustomScenarios.Remove(original);
                ConfigManger.Configs = configs;
                ServiceManager.Services = previous;
                File.Delete(path);
            }
            return true;
        }, HeadlessTest.Profile.Approval);
    }

    [TestMethod]
    public async Task ConfirmAsync_ToastMasksTokenAndDeniesDismissedOrStaleRequests()
    {
        await HeadlessTest.RunAsync(async () =>
        {
            using var lifetime = (ClassicDesktopStyleApplicationLifetime)Application.Current!.ApplicationLifetime!;
            var owner = lifetime.MainWindow = new Window
            {
                Width = 480, Height = 460, Content = new Ursa.Controls.OverlayDialogHost { IsAnimationDisabled = true }
            };
            var previous = ServiceManager.Services;
            var configs = ConfigManger.Configs;
            var config = TestConfig();
            using var services = new ServiceCollection().AddSingleton<IPromptService, DesktopPromptService>()
                .BuildServiceProvider();
            ServiceManager.Services = services;
            ConfigManger.Configs = new() { [config.Name] = config };
            try
            {
                owner.Show();
                Dispatcher.UIThread.RunJobs();
                ModalPromptContent Prompt()
                {
                    Dispatcher.UIThread.RunJobs();
                    return owner.GetVisualDescendants().OfType<ModalPromptContent>().Single();
                }
                var decision = McpAccess.ConfirmAsync("run", Token + new string((char)65, 4000), default);
                var toast = Prompt();
                var model = (ModalPromptViewModel)toast.DataContext!;
                Assert.IsFalse(model.Body.Contains(Token, StringComparison.Ordinal));
                StringAssert.Contains(model.Body, "••••");
                Assert.IsTrue(toast.GetVisualDescendants().OfType<ScrollViewer>().Any(s => s.Extent.Height > s.Viewport.Height));
                Assert.IsFalse(await McpAccess.ConfirmAsync("delete", "second", default).WaitAsync(TimeSpan.FromSeconds(3)));
                model.Close();
                Assert.IsFalse(await decision.WaitAsync(TimeSpan.FromSeconds(3)));

                using var cancellation = new CancellationTokenSource();
                decision = McpAccess.ConfirmAsync("run", "cancel", cancellation.Token);
                Prompt();
                cancellation.Cancel();
                Assert.IsFalse(await decision.WaitAsync(TimeSpan.FromSeconds(3)));
                Dispatcher.UIThread.RunJobs();
                Assert.IsFalse(owner.GetVisualDescendants().OfType<ModalPromptContent>().Any());

                decision = McpAccess.ConfirmAsync("run", "revoked", default);
                model = (ModalPromptViewModel)Prompt().DataContext!;
                config.mcpPermissions["run"] = McpPermission.Deny;
                model.Actions.Single(a => a.IsPrimary).Command.Execute(null);
                Assert.IsFalse(await decision.WaitAsync(TimeSpan.FromSeconds(3)));

                decision = McpAccess.ConfirmAsync("delete", "tray", default);
                Prompt();
                owner.Hide();
                Assert.IsFalse(await decision.WaitAsync(TimeSpan.FromSeconds(3)));
                owner.Show();
                Dispatcher.UIThread.RunJobs();
                Assert.IsFalse(owner.GetVisualDescendants().OfType<ModalPromptContent>().Any());
            }
            finally
            {
                owner.Close();
                ConfigManger.Configs = configs;
                ServiceManager.Services = previous;
            }
            return true;
        }, HeadlessTest.Profile.Approval);
    }

    private static KitopiaConfig TestConfig()
    {
        var config = new KitopiaConfig { mcpEnabled = true };
        // Never create, read or rotate an actual user's token in the transport fixture.
        typeof(KitopiaConfig).GetField("_mcpToken", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(config, new Lazy<string>(Token));
        return config;
    }

    private sealed class PlanClock : TimeProvider
    {
        public int Minute { get; set; }
        public override long GetTimestamp() => Minute * 60L * TimestampFrequency;
    }

    private static async Task<JsonElement> CallToolAsync(HttpClient client, string name, object arguments, bool denied)
    {
        var body = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name, arguments } });
        using var response = await client.PostAsync("/mcp", new StringContent(body, Encoding.UTF8, "application/json"));
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync();
        using var payload = JsonDocument.Parse(SseParser.Create(stream).Enumerate().Single().Data);
        var result = payload.RootElement.GetProperty("result");
        Assert.AreEqual(denied, result.TryGetProperty("isError", out var error) && error.GetBoolean(), result.ToString());
        var text = result.GetProperty("content")[0].GetProperty("text");
        if (denied) return text.Clone();
        var structured = result.GetProperty("structuredContent");
        var raw = JsonSerializer.Deserialize<JsonElement>(text.GetString()!);
        Assert.IsTrue(JsonElement.DeepEquals(raw.ValueKind == JsonValueKind.Array ? structured.GetProperty("items") : structured, raw));
        return structured.Clone();
    }

    private static async Task<string?> WaitForRunAsync(HttpClient client, string id, string expected)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            var state = await CallToolAsync(client, "scenario_run", new { action = "status", id }, false);
            Assert.IsFalse(state.TryGetProperty("groups", out _));
            var status = state.GetProperty("status").GetString();
            if (status == expected) return state.TryGetProperty("stopId", out var stop) ? stop.GetString() : null;
            Assert.IsTrue(status is "running" or "paused", state.ToString());
            await Task.Delay(10, timeout.Token);
        }
    }

    [TestMethod]
    public Task ScenarioRun_WatchPagesOriginalPortAndVariableTextOnlyAtAuthorizedStop() => WithTransportAsync(async (client, clock) =>
    {
        var configs = ConfigManger.Configs;
        var previous = ServiceManager.Services;
        using var services = ScenarioPersistenceTests.CreateServices();
        using var graph = ScenarioGraphEditing.Create();
        var start = (ScenarioMethodNode)graph.Nodes[0];
        var source = new ScenarioMethod(ScenarioMethodType.VariableGet)
            { ValueName = "source", ValueDataType = typeof(string) }.GenerateNode();
        var assign = new ScenarioMethod(ScenarioMethodType.VariableSet)
            { ValueName = "result", ValueDataType = typeof(string) }.GenerateNode();
        var original = "{\"s\":\"" + new string('a', 4089) + "\U0001F680中文\"}\r\n";
        graph.Values.Add("source", new CustomScenarioValue(typeof(string), original));
        graph.Values.Add("result", new CustomScenarioValue(typeof(string), "previous"));
        for (var i = 0; i < 62; i++) graph.Values.Add($"number{i}", new CustomScenarioValue(typeof(int), i));
        graph.Values.Add("empty", new CustomScenarioValue(typeof(string), ""));
        graph.Nodes.Add(source);
        graph.Nodes.Add(assign);
        graph.Connections.Add(new ConnectionItem { Source = start.Output[0], Target = assign.Input[0] });
        graph.Connections.Add(new ConnectionItem { Source = source.Output[1], Target = assign.Input[1] });
        var config = TestConfig();
        config.mcpPermissions["run"] = config.mcpPermissions["result"] = McpPermission.Allow;
        ServiceManager.Services = services;
        ConfigManger.Configs = new() { [config.Name] = config };
        CustomScenarioManger.CustomScenarios.Add(graph);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        Task<JsonElement> Run(object arguments, bool denied = false) => CallToolAsync(client, "scenario_run", arguments, denied);
        try
        {
            var run = await Run(new { action = "debug", id = graph.Uuid, inputs = new { }, breakpoints = new[] { "n3" } });
            var id = run.GetProperty("runId").GetString()!;
            var stopId = await WaitForRunAsync(client, id, "paused");
            Assert.DoesNotContain("textLength", (await Run(new { action = "watch", id, stopId })).ToString());
            var watch = await Run(new { action = "watch", id, stopId, showText = true });
            Assert.DoesNotContain(new string('a', 501), watch.ToString());
            var inputs = watch.GetProperty("groups").EnumerateArray().Single(g =>
                g.GetProperty("title").GetString() == Lang.Get("lang.kitopia.editor.debug_inputs"));
            var port = inputs.GetProperty("values")[0];
            Assert.AreEqual(original.Length, port.GetProperty("textLength").GetInt32());
            var group = inputs.GetProperty("group").GetInt32();
            var index = port.GetProperty("index").GetInt32();
            var request = new { action = "watch", id, stopId, showText = true, text = new { group, index, offset = 0 } };
            var page = await Run(request);
            Assert.IsFalse(page.TryGetProperty("groups", out _));
            Assert.AreEqual(original.Length, page.GetProperty("total").GetInt32());
            var offset = page.GetProperty("nextOffset").GetInt32();
            Assert.AreEqual(4095, offset);
            var next = request with { text = new { group, index, offset } };
            config.mcpPermissions["result"] = McpPermission.Deny;
            StringAssert.Contains((await Run(next, true)).GetString(), "ACCESS_DENIED");
            config.mcpPermissions["result"] = McpPermission.Allow;
            var tail = await Run(next);
            Assert.AreEqual(original, page.GetProperty("text").GetString() + tail.GetProperty("text").GetString());
            Assert.IsFalse(tail.TryGetProperty("nextOffset", out _));
            StringAssert.Contains((await Run(request with { showText = false }, true)).GetString(), "INVALID_RUN_ARGUMENTS");
            StringAssert.Contains((await Run(request with { text = new { group, index, offset = 4096 } }, true)).GetString(), "INVALID_TEXT_OFFSET");
            StringAssert.Contains((await Run(new { action = "watch", id, stopId, showText = true, text = new { group, index, limit = 16385 } }, true)).GetString(), "INVALID_RUN_ARGUMENTS");

            var more = await Run(new { action = "watch", id, stopId, showText = true, valueOffset = 64 });
            var stored = more.GetProperty("groups").EnumerateArray().Single(g => g.GetProperty("total").GetInt32() == 65);
            group = stored.GetProperty("group").GetInt32();
            var empty = stored.GetProperty("values")[0];
            Assert.AreEqual(64, empty.GetProperty("index").GetInt32());
            Assert.AreEqual(0, empty.GetProperty("textLength").GetInt32());
            var blank = await Run(request with { text = new { group, index = 64, offset = 0 } });
            Assert.AreEqual("", blank.GetProperty("text").GetString());
            StringAssert.Contains((await Run(request with { text = new { group, index = 63, offset = 0 } }, true)).GetString(), "TEXT_UNAVAILABLE");

            await Run(new { action = "inspectResult", id, stopId });
            stopId = await WaitForRunAsync(client, id, "paused");
            StringAssert.Contains((await Run(next, true)).GetString(), "STALE_STOP");
            var after = await Run(new { action = "watch", id, stopId, showText = true });
            var written = after.GetProperty("groups").EnumerateArray().Single(g =>
                g.GetProperty("title").GetString() == Lang.Get("lang.kitopia.editor.debug_written"));
            group = written.GetProperty("group").GetInt32();
            var changed = written.GetProperty("values")[1];
            index = changed.GetProperty("index").GetInt32();
            Assert.AreEqual(8, changed.GetProperty("beforeTextLength").GetInt32());
            var old = await Run(new { action = "watch", id, stopId, showText = true, text = new { group, index, before = true, limit = 4 } });
            Assert.AreEqual("prev", old.GetProperty("text").GetString());
            await Run(new { action = "continue", id, stopId });
            await WaitForRunAsync(client, id, "completed");
        }
        finally
        {
            CustomScenarioManger.CustomScenarios.Remove(graph);
            ConfigManger.Configs = configs;
            ServiceManager.Services = previous;
        }
    }, useDispatcher: true);

    [TestMethod]
    public Task ScenarioRun_DebugUsesIsolatedStopsAndSeparateResultPermission() => WithTransportAsync(async (client, clock) =>
    {
        var configs = ConfigManger.Configs;
        var previous = ServiceManager.Services;
        using var services = ScenarioPersistenceTests.CreateServices();
        using var graph = ScenarioGraphEditing.Create();
        var start = (ScenarioMethodNode)graph.Nodes[0];
        start.HasBreakpoint = true;
        var expression = new ScenarioMethod(ScenarioMethodType.Expression).GenerateNode();
        expression.Input[2].InputObject.Value = 20d;
        expression.Input[3].InputObject.Value = 22d;
        var last = new ScenarioMethod(ScenarioMethodType.OneToTwo).GenerateNode();
        graph.Nodes.Add(expression);
        graph.Nodes.Add(last);
        graph.Connections.Add(new ConnectionItem { Source = start.Output[0], Target = expression.Input[0] });
        graph.Connections.Add(new ConnectionItem { Source = expression.Output[0], Target = last.Input[0] });
        var config = TestConfig();
        config.mcpPermissions["run"] = config.mcpPermissions["result"] = McpPermission.Deny;
        ServiceManager.Services = services;
        ConfigManger.Configs = new() { [config.Name] = config };
        CustomScenarioManger.CustomScenarios.Add(graph);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        Task<JsonElement> Run(object arguments, bool denied = false) => CallToolAsync(client, "scenario_run", arguments, denied);
        static IEnumerable<string?> Summaries(JsonElement watch) => watch.GetProperty("groups").EnumerateArray()
            .SelectMany(g => g.GetProperty("values").EnumerateArray()).Select(v => v.GetProperty("summary").GetString());
        try
        {
            var debug = new { action = "debug", id = graph.Uuid, inputs = new { }, breakpoints = new[] { "n2" } };
            StringAssert.Contains((await Run(debug, true)).GetString(), "ACCESS_DENIED");
            config.mcpPermissions["run"] = McpPermission.Allow;
            StringAssert.Contains((await Run(debug with { breakpoints = ["n99"] }, true)).GetString(), "UNKNOWN_BREAKPOINT");
            Assert.IsFalse(graph.IsRunning);
            var id = (await Run(debug)).GetProperty("runId").GetString()!;
            var stopId = await WaitForRunAsync(client, id, "paused");
            var watch = new { action = "watch", id, stopId };
            StringAssert.Contains((await Run(watch, true)).GetString(), "ACCESS_DENIED");
            config.mcpPermissions["result"] = McpPermission.Allow;
            var before = await Run(watch);
            Assert.AreEqual("n2", before.GetProperty("nodeId").GetString());
            Assert.IsFalse(before.GetProperty("isResult").GetBoolean());
            Assert.Contains("••••", Summaries(before));
            Assert.DoesNotContain("x + y", Summaries(before));
            var revealed = await Run(new { action = "watch", id, stopId, showText = true });
            Assert.Contains("x + y", Summaries(revealed));
            Assert.DoesNotContain("x + y", Summaries(await Run(watch)));
            StringAssert.Contains((await Run(new { action = "watch", id, stopId, frame = 1 }, true)).GetString(), "INVALID_FRAME");
            config.mcpPermissions["run"] = McpPermission.Deny;
            StringAssert.Contains((await Run(new { action = "step", id, stopId }, true)).GetString(), "ACCESS_DENIED");
            config.mcpPermissions["run"] = McpPermission.Allow;
            await Run(new { action = "inspectResult", id, stopId });
            var resultStop = await WaitForRunAsync(client, id, "paused");
            Assert.AreNotEqual(stopId, resultStop);
            StringAssert.Contains((await Run(new { action = "continue", id, stopId }, true)).GetString(), "STALE_STOP");
            var after = await Run(watch with { stopId = resultStop });
            Assert.IsTrue(after.GetProperty("isResult").GetBoolean());
            Assert.Contains("42", Summaries(after));
            StringAssert.Contains((await Run(new { action = "inspectResult", id, stopId = resultStop }, true)).GetString(), "ALREADY_AT_RESULT");
            await Run(new { action = "step", id, stopId = resultStop });
            stopId = await WaitForRunAsync(client, id, "paused");
            Assert.AreEqual("n3", (await Run(watch with { stopId = stopId })).GetProperty("nodeId").GetString());
            await Run(new { action = "continue", id, stopId });
            await WaitForRunAsync(client, id, "completed");
            Assert.AreEqual("completed", (await Run(new { action = "result", id })).GetProperty("status").GetString());

            id = (await Run(debug with { breakpoints = [] })).GetProperty("runId").GetString()!;
            stopId = await WaitForRunAsync(client, id, "paused");
            Assert.AreEqual("start", (await Run(watch with { id = id, stopId = stopId })).GetProperty("nodeId").GetString());
            await Run(new { action = "breakpoints", id, stopId, breakpoints = new[] { "n3" } });
            await Run(new { action = "continue", id, stopId });
            stopId = await WaitForRunAsync(client, id, "paused");
            Assert.AreEqual("n3", (await Run(watch with { id = id, stopId = stopId })).GetProperty("nodeId").GetString());
            await Run(new { action = "stop", id });
            await WaitForRunAsync(client, id, "cancelled");
            Assert.IsFalse(graph.IsRemoteDebugging);
            Assert.IsTrue(start.HasBreakpoint);
            Assert.IsFalse(expression.HasBreakpoint || last.HasBreakpoint);
            id = (await Run(new { action = "start", id = graph.Uuid, inputs = new { } })).GetProperty("runId").GetString()!;
            await WaitForRunAsync(client, id, "completed");
            StringAssert.Contains((await Run(new { action = "pause", id }, true)).GetString(), "NO_ACTIVE_DEBUG_RUN");

            // A protected argument returned unchanged has a new, otherwise unprotected output port.
            var source = new ScenarioMethod(ScenarioMethodType.VariableGet)
                { ValueName = "secret", ValueDataType = typeof(string) }.GenerateNode();
            graph.Values.Add("secret", new CustomScenarioValue(typeof(string), "never-display"));
            source.Output[1].HidePreview = true;
            var call = new ScenarioMethod(ScenarioMethodType.Call).GenerateNode();
            var function = new ScenarioMethod(ScenarioMethodType.Function).GenerateNode();
            var ret = new ScenarioMethod(ScenarioMethodType.FunctionReturn).GenerateNode();
            graph.Nodes.Add(source);
            graph.Nodes.Add(call);
            graph.Nodes.Add(function);
            graph.Nodes.Add(ret);
            Assert.IsTrue(TaskEditorViewModel.TryConnect(graph, last.Output[0], call.Input[0], null));
            Assert.IsTrue(TaskEditorViewModel.TryConnect(graph, source.Output[1], call.Input[2], null));
            Assert.IsTrue(TaskEditorViewModel.TryConnect(graph, function.Output[1], ret.Input[1], null));
            id = (await Run(debug with { breakpoints = ["n7"] })).GetProperty("runId").GetString()!;
            stopId = await WaitForRunAsync(client, id, "paused");
            var nested = await Run(new { action = "watch", id, stopId, showText = true });
            Assert.AreEqual(2, nested.GetProperty("frames").GetArrayLength());
            Assert.DoesNotContain("never-display", nested.ToString());
            var caller = await Run(new { action = "watch", id, stopId, frame = 1, showText = true });
            Assert.AreEqual("n5", caller.GetProperty("nodeId").GetString());
            Assert.DoesNotContain("never-display", caller.ToString());
            var stored = caller.GetProperty("groups").EnumerateArray().Single(g =>
                g.GetProperty("title").GetString() == Lang.Get("lang.kitopia.editor.stored"));
            var secret = stored.GetProperty("values")[0];
            Assert.IsFalse(secret.TryGetProperty("textLength", out _));
            var text = new { group = stored.GetProperty("group").GetInt32(), index = secret.GetProperty("index").GetInt32() };
            var denied = await Run(new { action = "watch", id, stopId, frame = 1, showText = true, text }, true);
            StringAssert.Contains(denied.GetString(), "TEXT_UNAVAILABLE");
            await Run(new { action = "continue", id, stopId });
            await WaitForRunAsync(client, id, "completed");
            Assert.IsFalse(graph.IsRemoteDebugging);
            Assert.AreEqual("never-display", call.Output[1].RuntimeValue);
            var result = await Run(new { action = "result", id });
            Assert.AreEqual("••••", result.GetProperty("nodes")[5].GetProperty("outputs")[1].GetString());
            Assert.DoesNotContain("never-display", result.ToString());
        }
        finally
        {
            CustomScenarioManger.CustomScenarios.Remove(graph);
            ConfigManger.Configs = configs;
            ServiceManager.Services = previous;
        }
    }, useDispatcher: true);

    [TestMethod]
    public async Task ScenarioRun_ManualDebugPausesOnRequestAndServerShutdownCancelsStop()
    {
        await HeadlessTest.RunAsync(async () =>
        {
            var configs = ConfigManger.Configs;
            var previous = ServiceManager.Services;
            using var services = ScenarioPersistenceTests.CreateServices();
            var registry = services.GetRequiredService<ActionRegistry>();
            using var provider = new ServiceCollection().AddSingleton(registry)
                .AddSingleton<ITaskEditorOpenService, TaskEditorOpenService>().BuildServiceProvider();
            using var graph = ScenarioGraphEditing.Create();
            graph.TickIntervalSecond = 0.1;
            var tick = (ScenarioMethodNode)graph.Nodes[1];
            var node = new ScenarioMethod(ScenarioMethodType.OneToTwo).GenerateNode();
            graph.Nodes.Add(node);
            graph.Connections.Add(new ConnectionItem { Source = tick.Output[0], Target = node.Input[0] });
            using var registration = registry.Register(graph);
            var config = TestConfig();
            config.mcpPermissions["run"] = McpPermission.Allow;
            ConfigManger.Configs = new() { [config.Name] = config };
            ServiceManager.Services = services;
            CustomScenarioManger.CustomScenarios.Add(graph);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                using (var tools = new ScenarioTools(provider))
                {
                    var run = await tools.Run("debug", graph.Uuid, timeout.Token);
                    var id = run.StructuredContent!.Value.GetProperty("runId").GetString()!;
                    async Task<string> StopId()
                    {
                        while (true)
                        {
                            var state = (await tools.Run("status", id, timeout.Token)).StructuredContent!.Value;
                            if (state.TryGetProperty("stopId", out var stop)) return stop.GetString()!;
                            Assert.AreEqual("running", state.GetProperty("status").GetString());
                            await Task.Delay(10, timeout.Token);
                        }
                    }
                    var first = await StopId();
                    Assert.IsTrue(graph.IsRemoteDebugging);
                    // No TaskEditor is registered: even queued opens must stop before resolving a window.
                    provider.GetRequiredService<ITaskEditorOpenService>().Open(graph);
                    Dispatcher.UIThread.RunJobs();
                    await tools.Run("continue", id, timeout.Token, stopId: first);
                    await tools.Run("pause", id, timeout.Token);
                    Assert.AreNotEqual(first, await StopId());
                    Assert.IsTrue(graph.IsRunning);
                }
                while (graph.IsRunning || graph.IsRemoteDebugging) await Task.Delay(10, timeout.Token);
            }
            finally
            {
                CustomScenarioManger.CustomScenarios.Remove(graph);
                ConfigManger.Configs = configs;
                ServiceManager.Services = previous;
            }
            return true;
        });
    }

    [TestMethod]
    public Task ToolCalls_StatelessRequestsShareDraft_StaleEditAndUnapprovedSaveFail() => WithTransportAsync(async (client, clock) =>
    {
        var configs = ConfigManger.Configs;
        var config = TestConfig();
        ConfigManger.Configs = new() { [config.Name] = config };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        try
        {
            Task<JsonElement> Call(string name, object arguments, bool denied = false) =>
                CallToolAsync(client, name, arguments, denied);
            var capabilities = await Call("scenario_nodes", new { mode = "capabilities" });
            Assert.AreEqual(8, capabilities.GetProperty("graph").GetProperty("maxConditionDepth").GetInt32());
            Assert.AreEqual(10, capabilities.GetProperty("graph").GetProperty("fixedBranchMax").GetInt32());
            var plan = await Call("scenario_nodes", new { mode = "plan", queries = new[] { "Condition", "builtin:Condition", "nonexistent_node_query_xyz" } });
            Assert.AreEqual(1, plan.GetProperty("nodes").EnumerateObject().Count());
            Assert.AreEqual("builtin:Condition", plan.GetProperty("byTerm").GetProperty("Condition")[0].GetString());
            Assert.AreEqual(0, plan.GetProperty("byTerm").GetProperty("nonexistent_node_query_xyz").GetArrayLength());
            StringAssert.Contains(plan.GetProperty("steps").GetString()!, "thenResult");
            Assert.IsTrue(JsonElement.DeepEquals(capabilities.GetProperty("entries"), plan.GetProperty("entries")));
            var version = plan.GetProperty("catalogVersion").GetString();
            var rules = await Call("scenario_nodes", new { mode = "capabilities", catalogVersion = version });
            Assert.IsFalse(rules.TryGetProperty("entries", out _));
            Assert.IsFalse(rules.TryGetProperty("steps", out _));
            Assert.IsTrue(JsonElement.DeepEquals(capabilities.GetProperty("graph"), rules.GetProperty("graph")));
            var brief = await Call("scenario_nodes", new { mode = "plan", queries = new[] { "当前目录", "Condition" }, compact = true });
            Assert.IsFalse(brief.TryGetProperty("steps", out _));
            Assert.IsFalse(brief.TryGetProperty("entries", out _));
            Assert.AreEqual("$entry.directory", brief.GetProperty("refByTerm").GetProperty("当前目录").GetString());
            Assert.IsTrue(brief.GetProperty("nodes").TryGetProperty("builtin:Condition", out _));
            var changed = await Call("scenario_nodes", new { mode = "capabilities", compact = true, catalogVersion = "old" });
            Assert.IsTrue(changed.TryGetProperty("steps", out _));
            var delta = await Call("scenario_nodes", new { mode = "plan", catalogVersion = version, knownIds = new[] { "builtin:Condition" },
                queries = new[] { "右键", "资源管理器", "循环", "判断" } });
            Assert.AreEqual("Explorer", delta.GetProperty("entryByTerm").GetProperty("右键").GetString());
            Assert.AreEqual("Explorer", delta.GetProperty("entryByTerm").GetProperty("资源管理器").GetString());
            Assert.AreEqual("builtin:ForEach", delta.GetProperty("nodes").EnumerateObject().Single().Name);
            Assert.AreEqual("builtin:Condition", delta.GetProperty("byTerm").GetProperty("判断")[0].GetString());
            Assert.IsFalse(delta.TryGetProperty("entries", out _));
            Assert.IsFalse(delta.TryGetProperty("steps", out _));
            var refresh = await Call("scenario_nodes", new { mode = "plan", query = "Condition", catalogVersion = "old", knownIds = new[] { "builtin:Condition" } });
            Assert.IsTrue(refresh.TryGetProperty("steps", out _));
            Assert.IsTrue(refresh.GetProperty("nodes").TryGetProperty("builtin:Condition", out _));
            var invalid = await Call("scenario_edit", new { steps = new[] { new { id = "test", use = "if", args = new { value = "$unknown" } } } }, true);
            StringAssert.Contains(invalid.GetString()!, "INVALID_REFERENCE");
            StringAssert.Contains(capabilities.GetProperty("entries").GetProperty("Explorer").GetString()!, "files:files");
            StringAssert.Contains(capabilities.GetProperty("declarations").GetString()!, "VariableGet:name");
            var unknown = await Call("scenario_nodes", new { ids = new[] { "VariableGet:backupDir" } }, true);
            StringAssert.Contains(unknown.GetString()!, "draftId");
            Assert.IsFalse((await Call("scenario_nodes", new { mode = "check", fromType = "double", toType = "int32" }))
                .GetProperty("compatible").GetBoolean());
            var preflight = new { dryRun = true, entry = "Explorer", name = "流程",
                steps = new[] { new { id = "split", use = "builtin:OneToMany", args = new { value = 3 } } } };
            var trial = await Call("scenario_edit", preflight);
            Assert.IsFalse(trial.TryGetProperty("draftId", out _));
            Assert.AreEqual(0, trial.GetProperty("revision").GetInt32());
            Assert.IsTrue(trial.GetProperty("layoutValid").GetBoolean());
            var planId = trial.GetProperty("planId").GetString();
            var idle = (await Call("scenario_edit", preflight)).GetProperty("planId").GetString();
            var capped = (await Call("scenario_edit", preflight)).GetProperty("planId").GetString();
            for (var minute = 4; minute < 60; minute += 4)
            {
                clock.Minute = minute;
                await Call("scenario_nodes", new { planId, query = "Condition" });
                await Call("scenario_nodes", new { planId = capped, mode = "capabilities" });
                if (minute != 4) continue;
                await Call("scenario_nodes", new { query = "Condition" });
                await Call("scenario_nodes", new { planId = idle, mode = "invalid" }, true);
                clock.Minute = 5;
                StringAssert.Contains((await Call("scenario_nodes", new { planId = idle }, true)).GetString(), "PLAN_NOT_FOUND");
                StringAssert.Contains((await Call("scenario_edit", new { planId = idle }, true)).GetString(), "PLAN_NOT_FOUND");
            }
            clock.Minute = 59;
            StringAssert.Contains((await Call("scenario_edit", new { planId, name = "override" }, true)).GetString(), "INVALID_PLAN");
            config.mcpPermissions["draft"] = McpPermission.Deny;
            StringAssert.Contains((await Call("scenario_edit", new { planId }, true)).GetString(), "ACCESS_DENIED");
            config.mcpPermissions.Remove("draft");
            var committed = await Call("scenario_edit", new { planId, includeGraph = true });
            var plannedId = committed.GetProperty("draftId").GetString();
            var validation = await Call("scenario_validate", new { draftId = plannedId });
            foreach (var field in validation.EnumerateObject())
                Assert.IsTrue(JsonElement.DeepEquals(field.Value, committed.GetProperty(field.Name)), field.Name);
            var read = await Call("scenario_get", new { id = plannedId, compact = true });
            Assert.IsTrue(JsonElement.DeepEquals(read.GetProperty("graph"), committed.GetProperty("graph")));
            Assert.IsFalse(committed.TryGetProperty("start", out _));
            Assert.AreEqual(1, committed.GetProperty("revision").GetInt32());
            Assert.AreEqual(trial.GetProperty("nodes").GetInt32(), committed.GetProperty("nodes").GetInt32());
            StringAssert.Contains((await Call("scenario_edit", new { planId }, true)).GetString(), "PLAN_NOT_FOUND");
            clock.Minute = 60;
            StringAssert.Contains((await Call("scenario_nodes", new { planId = capped }, true)).GetString(), "PLAN_NOT_FOUND");
            StringAssert.Contains((await Call("scenario_edit", new { planId = capped }, true)).GetString(), "PLAN_NOT_FOUND");
            var patch = new { draftId = plannedId, expectedRevision = 1, dryRun = true,
                operations = new[] { new { op = "set_metadata", name = "patched" } } };
            var patchPlan = await Call("scenario_edit", patch);
            var stalePlan = await Call("scenario_edit", patch);
            var updated = await Call("scenario_edit", new { planId = patchPlan.GetProperty("planId") });
            Assert.IsFalse(updated.TryGetProperty("graph", out _));
            Assert.IsTrue(updated.TryGetProperty("start", out _));
            Assert.AreEqual(2, updated.GetProperty("revision").GetInt32());
            Assert.AreEqual(plannedId, updated.GetProperty("draftId").GetString());
            StringAssert.Contains((await Call("scenario_edit", new { planId = stalePlan.GetProperty("planId"), includeGraph = true }, true)).GetString(), "REVISION_CONFLICT");
            var patched = await Call("scenario_get", new { id = plannedId });
            Assert.AreEqual("patched", patched.GetProperty("graph").GetProperty("name").GetString());
            var checkCatalog = await Call("scenario_edit", new { draftId = plannedId, expectedRevision = 2, dryRun = true,
                operations = Array.Empty<object>() });
            var palette = ScenarioMethodCategoryGroup.RootScenarioMethodCategoryGroup;
            var extra = new ScenarioMethodCategoryGroup { Name = "plan-change" };
            extra.Methods.Add("added", new ScenarioMethod(ScenarioMethodType.VariableGet)
                { ValueName = "newItem", ValueDataType = typeof(string) }.GenerateNode());
            palette.Childrens.Add(extra.Name, extra);
            try
            {
                var rejected = await Call("scenario_edit", new { planId = checkCatalog.GetProperty("planId") }, true);
                StringAssert.Contains(rejected.GetString(), "PLAN_STALE");
            }
            finally { palette.Childrens.Remove(extra.Name); }
            await Call("scenario_manage", new { action = "discard", id = plannedId, expectedRevision = 2 });
            var first = await Call("scenario_edit", new { operations = new object[] {
                new { op = "add_variable", name = "backupDir", type = "string" },
                new { op = "add_node", id = "flag", type = "constant:Boolean" },
                new { op = "set_value", port = "flag.i0", value = true },
                new { op = "add_node", id = "branch", type = "builtin:Condition" },
                new { op = "connect", from = "start.o0", to = "branch.i0" },
                new { op = "connect", from = "flag.o0", to = "branch.i1" },
                new { op = "arrange" } } });
            var id = first.GetProperty("draftId").GetString();
            var variables = await Call("scenario_nodes", new { draftId = id, ids = new[] { "VariableGet:backupDir", "VariableSet:backupDir" } });
            Assert.AreEqual("result", variables.GetProperty("items")[0].GetProperty("ports")[2].GetProperty("binding").GetString());
            Assert.AreEqual("value", variables.GetProperty("items")[1].GetProperty("ports")[1].GetProperty("binding").GetString());
            Assert.AreEqual(1, first.GetProperty("revision").GetInt32());
            var trialPatch = await Call("scenario_edit", new { draftId = id, expectedRevision = 1, dryRun = true, includeGraph = true,
                operations = new[] { new { op = "remove_node", id = "flag" } } });
            Assert.AreEqual(3, trialPatch.GetProperty("graph").GetProperty("total").GetInt32());
            Assert.IsFalse(trialPatch.TryGetProperty("draftId", out _));
            Assert.IsFalse(trialPatch.GetProperty("graphValid").GetBoolean());
            Assert.IsFalse(trialPatch.TryGetProperty("planId", out _));
            Assert.AreEqual("not_tested", trialPatch.GetProperty("execution").GetString());
            foreach (var (from, to, code) in new[] { ("start.flow", "branch.value", "TYPE_MISMATCH"),
                         ("flag.result", "branch.value", "DUPLICATE_CONNECTION"), ("branch.o0", "branch.flow", "CYCLE") })
            {
                var failure = await Call("scenario_edit", new { draftId = id, expectedRevision = 1,
                    operations = new[] { new { op = "connect", from, to } } }, true);
                var detail = JsonSerializer.Deserialize<JsonElement>(failure.GetString()!);
                Assert.AreEqual(code, detail.GetProperty("code").GetString());
                Assert.AreEqual(0, detail.GetProperty("operationIndex").GetInt32());
            }
            var compact = await Call("scenario_get", new { id, compact = true, layout = true });
            Assert.AreEqual(1, compact.GetProperty("revision").GetInt32());
            var root = compact.GetProperty("graph").GetProperty("nodes")[0];
            Assert.IsTrue(root.TryGetProperty("position", out _));
            Assert.IsFalse(root.TryGetProperty("ports", out _));
            var fail = await Call("scenario_edit", new { draftId = id, expectedRevision = 0, operations = Array.Empty<object>() }, true);
            StringAssert.Contains(fail.ToString(), "REVISION_CONFLICT");
            Assert.IsTrue((await Call("scenario_validate", new { draftId = id })).GetProperty("valid").GetBoolean());
            var denied = await Call("scenario_manage", new { action = "save", id, expectedRevision = 1 }, true);
            StringAssert.Contains(denied.ToString(), "ACCESS_DENIED");
            Assert.AreEqual(4, (await Call("scenario_get", new { id })).GetProperty("graph").GetProperty("total").GetInt32());
            var large = await Call("scenario_edit", new { draftId = id, expectedRevision = 1, includeGraph = true,
                operations = Enumerable.Range(0, 28).Select(i => new { op = "add_node", id = "v" + i, type = "constant:Boolean" }) });
            var page = large.GetProperty("graph");
            Assert.AreEqual(30, page.GetProperty("nodes").GetArrayLength());
            Assert.AreEqual(30, page.GetProperty("nextOffset").GetInt32());
            var tail = (await Call("scenario_get", new { id, compact = true, offset = 30 })).GetProperty("graph");
            Assert.AreEqual(2, tail.GetProperty("nodes").GetArrayLength());
            Assert.IsFalse(tail.TryGetProperty("nextOffset", out _));
            await Call("scenario_manage", new { action = "discard", id, expectedRevision = 2 });
        }
        finally { ConfigManger.Configs = configs; }
    }, useDispatcher: true);

    private static async Task WithTransportAsync(Func<HttpClient, PlanClock, Task> test, bool useDispatcher = false)
    {
        if (useDispatcher)
        {
            await HeadlessTest.RunAsync(Serve);
        }
        else await Serve();

        async Task<bool> Serve()
        {
            var clock = new PlanClock();
            using var services = new ServiceCollection().AddSingleton<TimeProvider>(clock)
                .AddSingleton<ITaskEditorOpenService, TaskEditorOpenService>()
                .BuildServiceProvider();
            using var tools = new ScenarioTools(services);
            await using var server = new McpHttpServer(tools, 0, Token);
            using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
            {
                BaseAddress = new Uri($"http://{server.EndPoint}"),
                Timeout = TimeSpan.FromSeconds(10)
            };
            Assert.AreEqual("127.0.0.1", client.BaseAddress.Host);
            client.DefaultRequestHeaders.Accept.ParseAdd("application/json, text/event-stream");
            await test(client, clock);
            return true;
        }
    }
}
