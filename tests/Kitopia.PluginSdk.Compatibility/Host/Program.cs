using System.Reflection;
using Kitopia.Desktop.Features.Services.Plugin;
using PluginCore;
using PluginCore.Notifications;

var pluginPath = Path.GetFullPath(args[0]);
var baseline = AssemblyName.GetAssemblyName(Path.Combine(Path.GetDirectoryName(pluginPath)!, "PluginCore.dll"));
var current = typeof(IPlugin).Assembly.GetName();
var context = new AssemblyLoadContextH(pluginPath, "SDK compatibility", []);
var reference = context.Assembly.GetReferencedAssemblies().Single(a => a.Name == "PluginCore");
if (reference.FullName != baseline.FullName || current.Name != reference.Name || current.Version < reference.Version)
    throw new InvalidOperationException($"Unexpected SDK binding: {reference} / {baseline} / {current}");

// Keep the old SDK beside the plugin: the actual host loader must still share its own PluginCore.
var type = context.Assembly.GetType("KitopiaTest.PluginSdk.BaselinePlugin", throwOnError: true)!;
var services = (IServiceProvider)type.GetMethod(nameof(IPlugin.GetServiceProvider))!.Invoke(null, null)!;
var plugin = (IPlugin)services;
ServiceManager.Version = "fixture-product";
plugin.OnEnabled(services, []);
if (services.GetService(typeof(NotificationMessage)) is not NotificationMessage
    { Title: "Baseline plugin", Body: "fixture-product", Duration: null })
    throw new InvalidOperationException("The baseline plugin could not use shared notification and version APIs.");

await plugin.OnDisabledAsync();
if (services.GetService(typeof(NotificationMessage)) != null)
    throw new InvalidOperationException("The default OnDisabledAsync did not call the plugin's OnDisabled.");

Console.WriteLine($"PluginCore {reference.Version} plugin ran against shared SDK {ServiceManager.SdkVersion} ({current.Version}).");
