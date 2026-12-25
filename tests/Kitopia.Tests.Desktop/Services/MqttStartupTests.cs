using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using Kitopia.Desktop.Features.Services.MQTT;
using Kitopia.Desktop.Features.Services.Plugin;
using Kitopia.Desktop.Features.Utils;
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
    public async Task HandleAction_ActionIdBeforePluginRegistration_WaitsForReadinessAndPreservesFiles()
    {
        var previousServices = ServiceManager.Services;
        using var services = new ServiceCollection().AddSingleton<IActionRegistry, ActionRegistry>().BuildServiceProvider();
        ServiceManager.Services = services;
        try
        {
            Assert.IsFalse(MqttManager.PluginsReady.Task.IsCompleted);
            var action = new RecordingExplorerAction();
            string[] paths = [@"C:\Downloads\first document.png", @"C:\Downloads\第二个文件.png"];
            var payload = new JObject
            {
                ["actionId"] = action.Definition.Id,
                ["value"] = paths[0],
                ["values"] = JArray.FromObject(paths)
            };
            var pending = (Task)typeof(MqttManager).GetMethod("HandleAction", BindingFlags.NonPublic | BindingFlags.Static)!
                .Invoke(null, [StartupAction.None, payload])!;
            Assert.IsFalse(pending.IsCompleted, "A request arriving before plugin registration must remain pending.");
            Assert.IsNull(action.Context);
            using var registration = services.GetRequiredService<IActionRegistry>().Register(action);
            Assert.IsFalse(pending.IsCompleted, "Registration alone must not release the startup gate.");
            MqttManager.PluginsReady.TrySetResult();
            await pending.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsNotNull(action.Context);
            Assert.AreEqual(ActionOrigin.Explorer, action.Context.Origin);
            CollectionAssert.AreEqual(paths, action.Context.GetValue<IReadOnlyList<string>>("files")!.ToArray());
        }
        finally
        {
            MqttManager.PluginsReady.TrySetResult();
            ServiceManager.Services = previousServices;
        }
    }

    private sealed class RecordingExplorerAction : IAction
    {
        public ActionDefinition Definition { get; } = new()
        {
            Id = "test/startup-action", Name = "Startup action", Description = "Startup action",
            Category = "Test", IconSymbol = 0, Order = 0, Surfaces = ActionSurface.Explorer,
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
