using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Messaging;
using Kitopia.Desktop.Features.Mcp;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Utils;
using Kitopia.Desktop.Pages;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.Config;
using PluginCore.CustomScenario.Attribute.ConfigField;
using SettingsExpander = Kitopia.Desktop.Controls.SettingsExpander.SettingsExpander;

namespace KitopiaTest.Services;

[TestClass]
[DoNotParallelize]
public sealed class SettingPageSaveTests
{
    [TestMethod]
    public async Task Settings_InitializationAndRapidEdits_SaveOnceAndFlushOnUnload()
    {
        await HeadlessTest.RunAsync(async () =>
        {
            var originalServices = ServiceManager.Services;
            var originalConfigs = ConfigManger.Configs;
            using var provider = new ServiceCollection().BuildServiceProvider();
            ServiceManager.Services = provider;
            var key = "test-settings-save-" + Guid.NewGuid().ToString("N");
            var config = new SavingConfig { Name = key };
            ConfigManger.Configs = new Dictionary<string, ConfigBase> { [key] = config };
            var path = KitopiaPaths.GetConfigFilePath(key);
            var originalJson = JsonSerializer.Serialize(config, ConfigManger.DefaultOptions);
            File.WriteAllText(path, originalJson);
            var changes = 0;
            config.ConfigChanged += (_, _) => changes++;
            var saved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var recipient = new object();
            var notifications = 0;
            WeakReferenceMessenger.Default.Register<string, string>(recipient, "ConfigSave", (_, _) =>
            {
                notifications++;
                saved.TrySetResult();
            });
            var page = new SettingPage();
            var window = new Window { Content = page, Width = 900, Height = 700 };
            try
            {
                page.ChangeConfig(config);
                window.Show();
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(0, changes, "Opening settings must not publish changes or save initialized controls.");
                Assert.AreEqual(0, config.SaveCount);
                Assert.AreEqual(originalJson, File.ReadAllText(path));
                Assert.IsFalse(File.Exists(path + ".bak"));

                var rows = page.GetLogicalDescendants().OfType<SettingsExpander>().ToDictionary(row => (string)row.Header!);
                var textBox = (TextBox)rows["Title"].Footer!;
                var slider = ((Panel)rows["Level"].Footer!).Children.OfType<Slider>().Single();
                textBox.Text = "A";
                textBox.Text = "AB";
                textBox.Text = "ABC";
                for (var value = 1; value <= 20; value++) slider.Value = value;
                Assert.AreEqual("ABC", config.Title);
                Assert.AreEqual(20, config.Level);
                Assert.AreEqual(0, config.SaveCount);
                Assert.AreEqual(0, notifications);
                await saved.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.AreEqual(1, config.SaveCount);
                Assert.AreEqual(1, notifications);
                var restored = JsonSerializer.Deserialize<SavingConfig>(File.ReadAllText(path), ConfigManger.DefaultOptions)!;
                Assert.AreEqual("ABC", restored.Title);
                Assert.AreEqual(20, restored.Level);
                Assert.AreEqual(originalJson, File.ReadAllText(path + ".bak"));

                textBox.Text = "final";
                window.Content = null;
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual("final", JsonSerializer.Deserialize<SavingConfig>(File.ReadAllText(path), ConfigManger.DefaultOptions)!.Title);
                Assert.AreEqual(2, config.SaveCount);
                Assert.AreEqual(2, notifications);
            }
            finally
            {
                try { window.Close(); }
                finally
                {
                    WeakReferenceMessenger.Default.UnregisterAll(recipient);
                    ConfigManger.RemoveConfig(key);
                    ConfigManger.Configs = originalConfigs;
                    ServiceManager.Services = originalServices;
                    File.Delete(path);
                    File.Delete(path + ".bak");
                }
            }
            return true;
        });
    }

    [TestMethod]
    public async Task Settings_ConfigReplacedBeforeFlush_DoesNotSaveReplacement()
    {
        await HeadlessTest.RunAsync(() =>
        {
            var originalConfigs = ConfigManger.Configs;
            var key = "test-settings-replace-" + Guid.NewGuid().ToString("N");
            var path = KitopiaPaths.GetConfigFilePath(key);
            var original = new SavingConfig { Name = key };
            var replacement = new SavingConfig { Name = key };
            try
            {
                ConfigManger.Configs = new() { [key] = original };
                var page = new SettingPage();
                page.ChangeConfig(original);
                var row = page.GetLogicalDescendants().OfType<SettingsExpander>().Single(row => Equals(row.Header, "Title"));
                ((TextBox)row.Footer!).Text = "pending";
                Assert.AreEqual("pending", original.Title);
                ConfigManger.Configs[key] = replacement;
                page.ChangeConfig(replacement);
                Assert.AreEqual(0, original.SaveCount);
                Assert.AreEqual(0, replacement.SaveCount);
                Assert.IsFalse(File.Exists(path));
            }
            finally
            {
                ConfigManger.RemoveConfig(key);
                ConfigManger.Configs = originalConfigs;
                File.Delete(path);
            }
        });
    }

    private sealed class SettingsServer : IMcpServer
    {
        public int Restarts { get; private set; }
        public bool IsRunning { get; private set; }
        public string? Error => null;

        public Task RestartAsync()
        {
            Restarts++;
            IsRunning = McpAccess.Enabled;
            return Task.CompletedTask;
        }
    }

    [TestMethod]
    public async Task McpSettings_AutoSave_CoalescesPortEditsAndKeepsPermissionsLive()
    {
        await HeadlessTest.RunAsync(async () =>
        {
            var original = ConfigManger.Configs;
            var key = "test-mcp-settings-" + Guid.NewGuid().ToString("N");
            var path = KitopiaPaths.GetConfigFilePath(key);
            var config = new KitopiaConfig { Name = key };
            typeof(KitopiaConfig).GetField("_mcpToken", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(config, new Lazy<string>(new string('F', 64)));
            ConfigManger.Configs = new() { ["KitopiaConfig"] = config, [key] = config };
            var window = new Window { Width = 700, Height = 850 };
            try
            {
                var server = new SettingsServer();
                var model = new McpSettingsViewModel(config, server);
                await model.RefreshCommand.ExecutionTask!;
                var view = new McpSettingsView { DataContext = model };
                window.Content = new ScrollViewer { Content = view };
                window.Show();
                view.GetLogicalDescendants().OfType<Expander>().Single().IsExpanded = true;
                Dispatcher.UIThread.RunJobs();
                var toggle = view.GetLogicalDescendants().OfType<ToggleSwitch>().Single();
                var port = view.GetLogicalDescendants().OfType<TextBox>().Single();
                var permission = view.GetVisualDescendants().OfType<ComboBox>().First();
                Assert.IsFalse(File.Exists(path));
                Assert.AreEqual(0, server.Restarts);

                async Task ChangeAsync(Action edit)
                {
                    var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    void OnChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
                    {
                        if (e.PropertyName == nameof(model.IsBusy) && !model.IsBusy) completed.TrySetResult();
                    }
                    model.PropertyChanged += OnChanged;
                    edit();
                    await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    model.PropertyChanged -= OnChanged;
                }

                await ChangeAsync(() => toggle.IsChecked = true);
                Assert.IsTrue(model.IsRunning);
                Assert.AreEqual(1, server.Restarts);
                await ChangeAsync(() => permission.SelectedItem = McpPermission.Deny);
                Assert.AreEqual(McpPermission.Deny, config.mcpPermissions[model.Operations[0].Operation]);
                Assert.AreEqual(1, server.Restarts);
                await ChangeAsync(() =>
                {
                    port.Text = "3";
                    port.Text = "370";
                    port.Text = "37001";
                    Assert.AreEqual(30513, config.mcpPort);
                });
                Assert.AreEqual(2, server.Restarts);
                Assert.AreEqual("http://127.0.0.1:37001/mcp", model.Endpoint);
                var saved = JsonSerializer.Deserialize<KitopiaConfig>(File.ReadAllText(path), ConfigManger.DefaultOptions)!;
                Assert.AreEqual(37001, saved.mcpPort);
                Assert.IsTrue(saved.mcpEnabled);
                Assert.AreEqual(McpPermission.Deny, saved.mcpPermissions[model.Operations[0].Operation]);

                port.Text = "65536";
                Assert.AreEqual("lang.kitopia.mcp.invalid_port", model.PortHintKey);
                await ChangeAsync(() => toggle.IsChecked = false);
                Assert.IsFalse(model.IsRunning);
                Assert.AreEqual(37001, config.mcpPort);
                Assert.AreEqual(3, server.Restarts);
                await ChangeAsync(() => toggle.IsChecked = true);
                Assert.IsFalse(toggle.IsChecked);
                Assert.IsFalse(config.mcpEnabled);
                Assert.AreEqual(3, server.Restarts);
                port.Text = "37001";
                Assert.IsFalse(model.HasPendingPort);
                Assert.AreEqual(string.Empty, model.FeedbackKey);
                await ChangeAsync(() =>
                {
                    port.Text = "37002";
                    model.IsBusy = true;
                    window.Content = null;
                    Dispatcher.UIThread.RunJobs();
                    Assert.AreEqual(37001, config.mcpPort);
                    model.IsBusy = false;
                    Assert.AreEqual(37002, config.mcpPort);
                });
                Assert.AreEqual(37002, JsonSerializer.Deserialize<KitopiaConfig>(File.ReadAllText(path), ConfigManger.DefaultOptions)!.mcpPort);
                Assert.AreEqual(3, server.Restarts);
                config.Name = string.Empty;
                await ChangeAsync(() => model.Operations[0].Permission = McpPermission.Allow);
                Assert.AreEqual(McpPermission.Deny, model.Operations[0].Permission);
                Assert.AreEqual(McpPermission.Deny, config.mcpPermissions[model.Operations[0].Operation]);
                Assert.IsTrue(model.FeedbackKey.Contains("failed_to_save", StringComparison.Ordinal));
            }
            finally
            {
                try { window.Close(); }
                finally
                {
                    ConfigManger.RemoveConfig(key);
                    ConfigManger.Configs = original;
                    File.Delete(path);
                    File.Delete(path + ".bak");
                }
            }
            return true;
        });
    }

    public sealed class SavingConfig : ConfigBase
    {
        [ConfigField("Title", "")]
        public string Title = "initial";

        [ConfigField("Enabled", "", fieldType: ConfigFieldType.布尔)]
        public bool Enabled;

        [ConfigField("Count", "", fieldType: ConfigFieldType.整数, maxValue: 100)]
        public int Count = 5;

        [ConfigField("Level", "", fieldType: ConfigFieldType.整数滑块, maxValue: 100)]
        public int Level;

        [ConfigField("Ratio", "", fieldType: ConfigFieldType.浮点数, maxValue: 100)]
        public double Ratio = 1;

        [ConfigField<HotKeyType>("Mode", "")]
        public HotKeyType Mode = HotKeyType.Mouse;

        [JsonIgnore] public int SaveCount;
        public override void BeforeSave() => SaveCount++;
    }
}
