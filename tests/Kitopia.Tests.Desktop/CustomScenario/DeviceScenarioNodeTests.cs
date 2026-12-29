using System.Net;
using System.Text.Json;
using Kitopia.Desktop.Features.Services.Config;
using Microsoft.Extensions.DependencyInjection;
using ObservableCollections;
using OpenCvSharp;
using PluginCore;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Feature.DeviceCommunication.Application;
using Kitopia.Feature.DeviceCommunication.Discovery;
using Kitopia.Feature.DeviceCommunication.Messages.Chat;
using Kitopia.Feature.DeviceCommunication.Transport;

namespace KitopiaTest.CustomScenario;

[TestClass, DoNotParallelize]
public sealed class DeviceScenarioNodeTests
{
    [TestMethod]
    public async Task Editor_HostDeviceMethodsSurviveRoundTripWithoutPlugin()
    {
        var previous = ServiceManager.Services;
        using var discovery = new Discovery();
        using var services = new ServiceCollection().AddSingleton<IDeviceDiscoveryService>(discovery)
            .AddSingleton<IMessageAppService>(new Messages()).AddSingleton<DeviceScenarioNodes>().BuildServiceProvider();
        ServiceManager.Services = services;
        try
        {
            using var scenario = new Kitopia.Desktop.Features.CustomScenario.CustomScenario();
            var methods = ScenarioMethodCategoryGroup.ForEditor(null, scenario).Childrens["lang.kitopia.nodes.device.category"].Methods;
            Assert.AreEqual(4, methods.Count);
            foreach (var (id, node) in methods)
            {
                var json = JsonSerializer.Serialize(node, ConfigManger.DefaultOptions);
                var restored = JsonSerializer.Deserialize<ScenarioMethodNode>(json, ConfigManger.DefaultOptions);
                Assert.IsNotNull(restored, id);
                Assert.IsNotNull(restored.ScenarioMethod, id);
                Assert.AreEqual(id, restored.ScenarioMethod.MethodAbsolutelyName);
                Assert.AreEqual(node.Title, restored.Title);
                Assert.AreSame(services, restored.ScenarioMethod.ServiceProvider);
                if (id != "device.online") continue;
                Assert.IsTrue(await restored.InvokeAsync(default, [], new(), new(), new()));
                CollectionAssert.AreEqual(new[] { "lan", "ble", "dual" }, ((IReadOnlyList<string>)restored.Output[1].RuntimeValue!).ToArray());
                Assert.ThrowsExactly<JsonException>(() => JsonSerializer.Deserialize<ScenarioMethodNode>(
                    json.Replace(id, "device.unknown", StringComparison.Ordinal), ConfigManger.DefaultOptions));
            }
        }
        finally { ServiceManager.Services = previous; }
    }

    [TestMethod]
    public void CreateMethods_UsesStableHostIdsAndInjectedServices()
    {
        using var discovery = new Discovery();
        using var services = new ServiceCollection().AddSingleton<IDeviceDiscoveryService>(discovery)
            .AddSingleton<IMessageAppService>(new Messages()).AddSingleton<DeviceScenarioNodes>().BuildServiceProvider();
        var methods = DeviceScenarioNodes.CreateMethods(services).ToDictionary(method =>
        {
            Assert.IsNotNull(method.MethodId);
            return method.MethodId;
        });
        CollectionAssert.AreEquivalent(new[] { "device.online", "device.send-text", "device.send-file", "device.send-image" },
            methods.Keys.ToArray());
        foreach (var (id, method) in methods)
        {
            Assert.AreEqual(ScenarioMethodType.PluginMethod, method.Type);
            Assert.IsNull(method.PluginInfo);
            Assert.IsNotNull(method.Attribute, id);
            Assert.AreEqual(id, method.Attribute.Id);
            Assert.IsNotNull(method.Method, id);
            Assert.IsNotNull(method.Method.DeclaringType, id);
            Assert.IsNotNull(method.ServiceProvider, id);
            Assert.AreSame(services.GetRequiredService<DeviceScenarioNodes>(),
                method.ServiceProvider.GetRequiredService(method.Method.DeclaringType));
        }
    }

    [TestMethod]
    public void GetOnlineDevices_AlignsNamesAndIdsAndFiltersByRoute()
    {
        using var discovery = new Discovery();
        var nodes = new DeviceScenarioNodes(discovery, new Messages());
        var online = nodes.GetOnlineDevices();
        CollectionAssert.AreEqual(new[] { "lan", "ble", "dual" }, online.Ids.ToArray());
        CollectionAssert.AreEqual(new[] { "Desk", "Phone", "Phone" }, online.Names.ToArray());
        CollectionAssert.AreEqual(new[] { "lan", "dual" }, nodes.GetOnlineDevices(lanOnly: true).Ids.ToArray());
    }

    [TestMethod]
    public async Task SendText_UsesExactIdAndAutomaticTransportAndPropagatesCancellation()
    {
        using var discovery = new Discovery();
        var messages = new Messages();
        var nodes = new DeviceScenarioNodes(discovery, messages);
        using var cancellation = new CancellationTokenSource();
        await nodes.SendTextAsync("ble", " message ", cancellation.Token);
        Assert.AreEqual(("ble", " message ", cancellation.Token, ChatTransportPreference.Automatic), messages.Text);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await nodes.SendTextAsync("Phone", "wrong"));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await nodes.SendTextAsync("offline", "wrong"));
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await nodes.SendTextAsync("dual", "wrong", cancellation.Token));
        Assert.AreEqual(1, messages.Calls);
    }

    [TestMethod]
    public async Task SendAttachments_RejectsBluetoothOnlyAndEmptyImagesWithoutSending()
    {
        using var discovery = new Discovery();
        var messages = new Messages();
        var nodes = new DeviceScenarioNodes(discovery, messages);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await nodes.SendFileAsync("ble", "not-opened"));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await nodes.SendImageAsync("ble", default));
        await Assert.ThrowsAsync<ArgumentException>(async () => await nodes.SendImageAsync("lan", default));
        Assert.AreEqual(0, messages.Calls);
    }

    [TestMethod]
    public async Task SendFile_WaitsForStreamConsumptionAndSendsOnlyTheFileName()
    {
        using var discovery = new Discovery();
        var messages = new Messages();
        using var cancellation = new CancellationTokenSource();
        var path = Path.GetTempFileName();
        try
        {
            byte[] content = [0, 1, 2, 255];
            await File.WriteAllBytesAsync(path, content);
            await new DeviceScenarioNodes(discovery, messages).SendFileAsync("lan", path, cancellation.Token);
            Assert.AreEqual("lan", messages.DeviceId);
            Assert.AreEqual(cancellation.Token, messages.Token);
            Assert.IsNotNull(messages.File);
            Assert.AreNotEqual(Guid.Empty, messages.File.ChannelId);
            Assert.AreEqual("lan", messages.File.ConversationId);
            Assert.AreEqual(Path.GetFileName(path), messages.File.FileName);
            Assert.AreEqual(content.LongLength, messages.File.Length);
            CollectionAssert.AreEqual(content, messages.Bytes);
            Assert.IsFalse(messages.Stream!.CanRead);
        }
        finally { File.Delete(path); }
    }

    [TestMethod]
    public async Task SendImage_EncodesBorrowedPixelsAsPngAndLeavesSourceAlive()
    {
        using var discovery = new Discovery();
        var messages = new Messages();
        using var source = new Mat(2, 3, MatType.CV_8UC4, new Scalar(1, 2, 3, 4));
        using var cancellation = new CancellationTokenSource();
        await new DeviceScenarioNodes(discovery, messages).SendImageAsync("dual",
            new ScreenCaptureResult { Source = source }, cancellation.Token);
        Assert.IsFalse(source.IsDisposed);
        Assert.AreEqual("dual", messages.DeviceId);
        Assert.AreEqual(cancellation.Token, messages.Token);
        Assert.IsNotNull(messages.Image);
        Assert.AreNotEqual(Guid.Empty, messages.Image.TransferId);
        Assert.AreEqual("dual", messages.Image.ConversationId);
        Assert.AreEqual("image/png", messages.Image.ContentType);
        Assert.AreEqual(messages.Bytes.LongLength, messages.Image.SizeBytes);
        using var decoded = Cv2.ImDecode(messages.Bytes, ImreadModes.Unchanged);
        Assert.AreEqual(0d, Cv2.Norm(source, decoded));
        Assert.IsFalse(messages.Stream!.CanRead);
    }

    private sealed class Discovery : IDeviceDiscoveryService
    {
        private readonly ISynchronizedView<DiscoveredDevice, DiscoveredDevice> _view;

        public Discovery()
        {
            ObservableList<DiscoveredDevice> devices =
            [
                new() { Id = "lan", Name = "Desk", Ipv4Address = IPAddress.Loopback, TcpPort = 1234 },
                new() { Id = "ble", Name = "Phone", HasBluetooth = true },
                new() { Id = "dual", Name = "Phone", HasBluetooth = true, Ipv6Address = IPAddress.IPv6Loopback, TcpPort = 5678 },
                new() { Id = "offline", Ipv4Address = IPAddress.Loopback },
                new() { HasBluetooth = true }
            ];
            _view = devices.CreateView(device => device);
            Devices = _view.ToNotifyCollectionChanged();
        }

        public NotifyCollectionChangedSynchronizedViewList<DiscoveredDevice> Devices { get; }
        public Task StartAsync(CancellationToken token) => throw new NotSupportedException();
        public Task StopAsync() => throw new NotSupportedException();
        public void Dispose()
        {
            Devices.Dispose();
            _view.Dispose();
        }
    }

    private sealed class Messages : IMessageAppService
    {
        public int Calls;
        public (string, string, CancellationToken, ChatTransportPreference) Text;
        public string? DeviceId;
        public CancellationToken Token;
        public FileChatMessage? File;
        public ImageChatMessage? Image;
        public Stream? Stream;
        public byte[] Bytes = [];

        public ValueTask SendTextChatAsync(string deviceId, string text, CancellationToken cancellationToken,
            ChatTransportPreference transportPreference)
        {
            Calls++;
            Text = (deviceId, text, cancellationToken, transportPreference);
            return ValueTask.CompletedTask;
        }

        public ValueTask SendFileChatAsync(string deviceId, FileChatMessage message, Stream stream, CancellationToken token)
        {
            File = message;
            return ReadAsync(deviceId, stream, token);
        }

        public ValueTask SendImageChatAsync(string deviceId, ImageChatMessage message, Stream stream, CancellationToken token)
        {
            Image = message;
            return ReadAsync(deviceId, stream, token);
        }

        private async ValueTask ReadAsync(string deviceId, Stream stream, CancellationToken token)
        {
            Calls++;
            DeviceId = deviceId;
            Token = token;
            Stream = stream;
            await Task.Yield();
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, token);
            Bytes = buffer.ToArray();
        }

        public ValueTask AcceptFileAsync(string id, Guid transfer, string path, CancellationToken token) => throw new NotSupportedException();
        public ValueTask AcceptFileAsync(string id, Guid transfer, string path, Func<CancellationToken, ValueTask<Stream>> open,
            CancellationToken token) => throw new NotSupportedException();
        public ValueTask RejectFileAsync(string id, Guid transfer, string reason, CancellationToken token) => throw new NotSupportedException();
        public ValueTask CancelTransferAsync(string id, Guid transfer, string reason, CancellationToken token) => throw new NotSupportedException();
        public IAsyncEnumerable<DeviceMessageEvent> ReceiveAsync(CancellationToken token) => throw new NotSupportedException();
        public void UpdateDisplayContext(bool active, bool open, string? id) => throw new NotSupportedException();
        public void RequestOpenConversation(string id) => throw new NotSupportedException();
        public string? GetRequestedConversationId() => throw new NotSupportedException();
        public void ClearRequestedConversationId() => throw new NotSupportedException();
        public IncomingMessageDisplayMode ResolveIncomingDisplayMode(string id) => throw new NotSupportedException();
        public IncomingMessageDisplayMode ResolveIncomingDisplayMode(bool active, bool open, string id, string? selected) =>
            throw new NotSupportedException();
    }
}
