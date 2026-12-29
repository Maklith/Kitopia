using System.Reflection;
using OpenCvSharp;
using PluginCore;
using PluginCore.CustomScenario.Attribute.Scenario;
using Kitopia.Feature.DeviceCommunication.Application;
using Kitopia.Feature.DeviceCommunication.Discovery;
using Kitopia.Feature.DeviceCommunication.Messages.Chat;
using Kitopia.Feature.Localization;

namespace Kitopia.Desktop.Features.CustomScenario;

[ScenarioMethodCategory("lang.kitopia.nodes.device.category")]
public sealed class DeviceScenarioNodes(IDeviceDiscoveryService discovery, IMessageAppService messages)
{
    // Catalog checks need only method metadata; the execution path supplies the host provider.
    internal static IEnumerable<ScenarioMethod> CreateMethods(IServiceProvider? services, Type? host = null)
    {
        const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly;
        foreach (var method in (host ?? typeof(DeviceScenarioNodes)).GetMethods(flags))
        {
            if (method.GetCustomAttribute<ScenarioMethodAttribute>() is not { } attribute) continue;
            yield return new ScenarioMethod(ScenarioMethodType.PluginMethod)
            {
                Method = method, Attribute = attribute, MethodId = attribute.Id, ServiceProvider = services
            };
        }
    }

    [AutoUnbox]
    public sealed record OnlineDevices([property: AutoUnboxProperty] IReadOnlyList<string> Ids,
        [property: AutoUnboxProperty] IReadOnlyList<string> Names);

    [ScenarioMethodAttribute("lang.kitopia.nodes.device.online", "lanOnly=lang.kitopia.nodes.device.lan_only",
        "Ids=lang.kitopia.nodes.device.ids", "Names=lang.kitopia.nodes.device.names", Id = "device.online")]
    public OnlineDevices GetOnlineDevices([SelfInput] bool lanOnly = false, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        List<string> ids = [], names = [];
        foreach (var device in discovery.Devices)
        {
            if (string.IsNullOrWhiteSpace(device.Id) || !HasLan(device) && (lanOnly || !device.HasBluetooth)) continue;
            ids.Add(device.Id);
            names.Add(device.DisplayName);
        }
        return new OnlineDevices(ids, names);
    }

    private const string Target = "deviceId=lang.kitopia.nodes.device.id";

    [ScenarioMethodAttribute("lang.kitopia.nodes.device.send_text", Target, "text=lang.kitopia.nodes.text",
        Id = "device.send-text")]
    public ValueTask SendTextAsync([SelfInput] string deviceId, [SelfInput] string text, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        RequireOnline(deviceId, attachment: false);
        return messages.SendTextChatAsync(deviceId, text, ct);
    }

    [ScenarioMethodAttribute("lang.kitopia.nodes.device.send_file", Target, "path=lang.kitopia.nodes.device.file_path",
        Id = "device.send-file")]
    public async ValueTask SendFileAsync([SelfInput] string deviceId, [SelfInput] string path, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        RequireOnline(deviceId, attachment: true);
        await using var stream = File.OpenRead(path);
        var message = new FileChatMessage(deviceId, Guid.NewGuid(), Path.GetFileName(path), stream.Length);
        await messages.SendFileChatAsync(deviceId, message, stream, ct).ConfigureAwait(false);
    }

    [ScenarioMethodAttribute("lang.kitopia.nodes.device.send_image", Target, "image=lang.kitopia.nodes.picture",
        Id = "device.send-image")]
    public async ValueTask SendImageAsync([SelfInput] string deviceId, ScreenCaptureResult image, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        RequireOnline(deviceId, attachment: true);
        if (image.Source is not { IsDisposed: false } source || source.Empty())
            throw new ArgumentException(Lang.Get("lang.kitopia.nodes.device.invalid_image"), nameof(image));

        Cv2.ImEncode(".png", source, out var bytes);
        if (bytes.Length == 0)
            throw new InvalidOperationException(Lang.Get("lang.kitopia.nodes.device.invalid_image"));
        ct.ThrowIfCancellationRequested();
        using var stream = new MemoryStream(bytes, writable: false);
        var message = new ImageChatMessage(deviceId, Guid.NewGuid(), stream.Length, "image/png", false);
        await messages.SendImageChatAsync(deviceId, message, stream, ct).ConfigureAwait(false);
    }

    private static bool HasLan(DiscoveredDevice device) =>
        device.TcpPort is > 0 and <= 65535 && (device.HasIpv4 || device.HasIpv6);

    private void RequireOnline(string deviceId, bool attachment)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        var device = discovery.Devices.FirstOrDefault(item => item.Id == deviceId);
        if (device is not null && HasLan(device)) return;
        if (device is not { HasBluetooth: true })
            throw new InvalidOperationException(Lang.Get("lang.kitopia.nodes.device.offline"));
        if (attachment)
            throw new InvalidOperationException(Lang.Get("lang.kitopia.bluetooth_files_require_wlan"));
    }
}
