using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Kitopia.Desktop.Features.Services.MQTT;
using Kitopia.Desktop.Features.Services.Plugin;
using Microsoft.Extensions.DependencyInjection;
using MQTTnet.Server;
using Newtonsoft.Json.Linq;
using PluginCore;

namespace KitopiaTest.Services;

[TestClass]
[DoNotParallelize]
public sealed class MqttStartupTests
{
    private string _directory = null!;
    private string _portFilePath = null!;

    [TestInitialize]
    public void Initialize()
    {
        _directory = Path.Combine(Path.GetTempPath(), "Kitopia MQTT " + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        _portFilePath = Path.Combine(_directory, ".port");
    }

    [TestCleanup]
    public void Cleanup()
    {
        Directory.Delete(_directory, recursive: true);
    }

    [TestMethod]
    public async Task AcquirePortFileAsync_NewFile_AllowsReadersAndExcludesOtherWriters()
    {
        using var owner = await MqttManager.AcquirePortFileAsync(_portFilePath, []);
        Assert.IsNotNull(owner);
        owner.Write(Encoding.UTF8.GetBytes("6600"));
        owner.Flush();

        using var reader = new FileStream(_portFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var textReader = new StreamReader(reader);
        Assert.AreEqual("6600", await textReader.ReadToEndAsync());
        Assert.Throws<IOException>(() =>
        {
            using var contender = new FileStream(_portFilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        });
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AcquirePortFileAsync_StaleFile_ReusesFileWithoutDeletingIt(bool hidden)
    {
        if (hidden && !OperatingSystem.IsWindows()) return;
        await File.WriteAllTextAsync(_portFilePath, "invalid stale port");
        if (hidden) File.SetAttributes(_portFilePath, FileAttributes.Hidden);

        using var owner = await MqttManager.AcquirePortFileAsync(_portFilePath, []);
        Assert.IsNotNull(owner);
        owner.SetLength(0);
        owner.Write(Encoding.UTF8.GetBytes("6601"));
        owner.Flush();
        if (hidden) Assert.IsTrue(File.GetAttributes(_portFilePath).HasFlag(FileAttributes.Hidden));
    }

    [TestMethod]
    public async Task AcquirePortFileAsync_OwnerExitsDuringStartup_AcquiresReleasedFile()
    {
        using var owner = await MqttManager.AcquirePortFileAsync(_portFilePath, []);
        Assert.IsNotNull(owner);
        var pending = MqttManager.AcquirePortFileAsync(_portFilePath, []);
        Assert.IsFalse(pending.IsCompleted);
        owner.Dispose();

        using var nextOwner = await pending.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.IsNotNull(nextOwner);
    }

    [TestMethod]
    [DataRow(false, false, false)]
    [DataRow(true, false, false)]
    [DataRow(false, true, false)]
    [DataRow(true, true, false)]
    [DataRow(false, false, true)]
    [DataRow(true, false, true)]
    public async Task AcquirePortFileAsync_ExistingOwner_ForwardsArgumentsAfterBrokerStarts(bool delayedStartup, bool useActionId, bool companion)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var factory = new MqttServerFactory();
        using var server = factory.CreateMqttServer(factory.CreateServerOptionsBuilder()
            .WithDefaultEndpoint().WithDefaultEndpointBoundIPAddress(IPAddress.Loopback)
            .WithDefaultEndpointPort(port).Build());
        var received = new TaskCompletionSource<JObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.InterceptingPublishAsync += args =>
        {
            if (args.ApplicationMessage.Topic == "test")
                received.TrySetResult(JObject.Parse(Encoding.UTF8.GetString(args.ApplicationMessage.Payload.ToArray())));
            return Task.CompletedTask;
        };

        using var owner = await MqttManager.AcquirePortFileAsync(_portFilePath, []);
        Assert.IsNotNull(owner);
        string[] paths = [@"C:\Downloads\first document.png", @"C:\Downloads\第二个文件.png"];
        string[] arguments = companion ? ["kitopiaurl://repeatstartup?value=explorer-menu"] :
            [useActionId ? "-action-id:kitopiaex/batch-rename" : "-action:BatchRename",
            "-value:" + paths[0], paths[1]];
        Task<FileStream?>? pending = null;
        if (delayedStartup)
        {
            pending = MqttManager.AcquirePortFileAsync(_portFilePath, arguments);
            Assert.IsFalse(pending.IsCompleted);
        }

        await server.StartAsync();
        try
        {
            owner.Write(Encoding.UTF8.GetBytes(port.ToString()));
            owner.Flush();
            pending ??= MqttManager.AcquirePortFileAsync(_portFilePath, arguments);
            using var acquired = await pending.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.IsNull(acquired);
            var payload = await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (companion)
            {
                Assert.AreEqual((int)StartupAction.RepeatStartup, payload["type"]!.Value<int>());
                Assert.AreEqual("explorer-menu", payload["value"]!.Value<string>());
                return;
            }
            Assert.AreEqual((int)(useActionId ? StartupAction.None : StartupAction.BatchRename), payload["type"]!.Value<int>());
            if (useActionId) Assert.AreEqual("kitopiaex/batch-rename", payload["actionId"]!.Value<string>());
            Assert.AreEqual(paths[0], payload["value"]!.Value<string>());
            CollectionAssert.AreEqual(paths, payload["values"]!.ToObject<string[]>()!);
        }
        finally
        {
            await server.StopAsync();
        }
    }

    [TestMethod]
    public async Task HandleAction_ActionIdAndLegacyBeforeRegistration_WaitForReadinessAndPreserveExplorerChecks()
    {
        using var services = new ServiceCollection().AddSingleton<IActionRegistry, ActionRegistry>().BuildServiceProvider();
        var registry = services.GetRequiredService<IActionRegistry>();
        var handlers = StartupArgumentManager.Handlers;
        var legacy = new[] { StartupAction.BatchRename, StartupAction.ImageCompression, StartupAction.VideoCompression };
        var previousHandlers = handlers.Where(pair => legacy.Contains(pair.Key)).ToArray();
        try
        {
            foreach (var key in legacy) handlers.TryRemove(key, out _);
            Assert.IsFalse(MqttManager.PluginsReady.Task.IsCompleted);
            var action = new RecordingExplorerAction();
            string[] paths = [@"C:\Downloads\first document.png", @"C:\Downloads\第二个文件.png"];
            var payload = new JObject
            {
                ["actionId"] = action.Definition.Id,
                ["value"] = paths[0],
                ["values"] = JArray.FromObject(paths)
            };
            var pending = MqttManager.HandleAction(StartupAction.None, payload, services);
            var rename = new RecordingExplorerAction("kitopiaex/batch-rename");
            var pendingRename = MqttManager.ProcessLocalArgs(["-action:BatchRename", "-value:" + paths[0], paths[1]], services);
            Assert.IsFalse(pending.IsCompleted, "A request arriving before plugin registration must remain pending.");
            Assert.IsNull(action.Context);
            using var registration = registry.Register(action);
            using var renameRegistration = registry.Register(rename);
            Assert.IsFalse(pending.IsCompleted, "Registration alone must not release the startup gate.");
            Assert.IsFalse(pendingRename.IsCompleted);
            await HeadlessTest.RunAsync(async () =>
            {
                MqttManager.PluginsReady.TrySetResult();
                await Task.WhenAll(pending, pendingRename).WaitAsync(TimeSpan.FromSeconds(5));
                Assert.IsNotNull(rename.Context);
                Assert.AreEqual(ActionOrigin.Explorer, rename.Context.Origin);
                CollectionAssert.AreEqual(paths, rename.Context.GetValue<IReadOnlyList<string>>("files")!.ToArray());

                var image = new RecordingExplorerAction("kitopiaex/image-compression");
                using var imageRegistration = registry.Register(image);
                IReadOnlyList<string>? received = null;
                handlers[StartupAction.ImageCompression] = files =>
                {
                    received = files;
                    return Task.CompletedTask;
                };
                var forwarded = new JObject { ["values"] = JArray.FromObject(paths) };
                await MqttManager.HandleAction(StartupAction.ImageCompression, forwarded, services);
                CollectionAssert.AreEqual(paths, received!.ToArray());
                Assert.IsNull(image.Context, "A registered legacy callback must run instead of the action.");
                handlers.TryRemove(StartupAction.ImageCompression, out _);
                var packed = Uri.EscapeDataString(StartupArgumentManager.PackValues(paths));
                await MqttManager.ProcessLocalArgs([$"kitopiaurl://ImageCompression?values={packed}"], services);
                Assert.IsNotNull(image.Context);
                CollectionAssert.AreEqual(paths, image.Context.GetValue<IReadOnlyList<string>>("files")!.ToArray());

                var video = new RecordingExplorerAction("kitopiaex/video-compression", ActionSurface.Home);
                using var videoRegistration = registry.Register(video);
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    MqttManager.HandleAction(StartupAction.VideoCompression, forwarded, services));
                Assert.IsNull(video.Context);
                await Assert.ThrowsAsync<ArgumentException>(() => MqttManager.ProcessLocalArgs(["-action:BatchRename"], services));
                return true;
            });
            Assert.IsNotNull(action.Context);
            Assert.AreEqual(ActionOrigin.Explorer, action.Context.Origin);
            CollectionAssert.AreEqual(paths, action.Context.GetValue<IReadOnlyList<string>>("files")!.ToArray());
        }
        finally
        {
            MqttManager.PluginsReady.TrySetResult();
            foreach (var key in legacy) handlers.TryRemove(key, out _);
            foreach (var pair in previousHandlers) handlers[pair.Key] = pair.Value;
        }
    }

    private sealed class RecordingExplorerAction(string id = "test/startup-action", ActionSurface surfaces = ActionSurface.Explorer) : IAction
    {
        public ActionDefinition Definition { get; } = new()
        {
            Id = id, Name = "Startup action", Description = "Startup action",
            Category = "Test", IconSymbol = 0, Order = 0, Surfaces = surfaces,
            Inputs = [new ActionInputDefinition("files", ActionInputType.Files, Required: true, Multiple: true)]
        };
        public ActionContext? Context { get; private set; }
        public ValueTask ExecuteAsync(ActionContext context, CancellationToken cancellationToken = default)
        {
            Context = context;
            return ValueTask.CompletedTask;
        }
    }

    [TestMethod]
    public async Task AcquirePortFileAsync_LegacyExclusiveOwnerExits_AcquiresReleasedFile()
    {
        using var legacyOwner = new FileStream(_portFilePath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        legacyOwner.Write(Encoding.UTF8.GetBytes("6600"));
        legacyOwner.Flush();
        var pending = MqttManager.AcquirePortFileAsync(_portFilePath, []);
        Assert.IsFalse(pending.IsCompleted);
        legacyOwner.Dispose();

        using var nextOwner = await pending.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.IsNotNull(nextOwner);
    }
}
