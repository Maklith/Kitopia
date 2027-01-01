using System.Globalization;
using System.Reflection;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Threading.Channels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Kitopia.Desktop.Converter;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.ViewModel.Main;
using Kitopia.Desktop.Services;
using Kitopia.Feature.Avalonia.Controls;
using Kitopia.Feature.DeviceCommunication.Application;
using Kitopia.Feature.Avalonia.DeviceCommunication.ViewModels;
using Kitopia.Feature.Avalonia.DeviceCommunication.Views;
using Kitopia.Feature.DeviceCommunication.Diagnostics;
using Kitopia.Feature.DeviceCommunication.Discovery;
using Kitopia.Feature.DeviceCommunication.Messages.Chat;
using Kitopia.Feature.DeviceCommunication.Transport;
using Kitopia.Feature.Localization;
using Kitopia.Mobile.Services;
using Kitopia.Mobile.ViewModels;
using KitopiaTest.DeviceCommunication;
using Microsoft.Extensions.DependencyInjection;
using ObservableCollections;
using PluginCore;
using PluginCore.Config;

namespace KitopiaTest.Mobile;

[TestClass]
[DoNotParallelize]
public sealed class DeviceCommunicationPageViewModelResumeTests
{
    [TestMethod]
    [DataRow("zh-CN", false)]
    [DataRow("en-US", true)]
    public async Task NearbyDiscovery_ToggleAndStatus_AreVisibleWithoutDevices(string language, bool dark)
    {
        await HeadlessTest.RunAsync(async () =>
        {
            var originalLanguage = Lang.Current.Language;
            var originalTheme = Application.Current!.RequestedThemeVariant;
            Lang.Current.UseLanguage(language);
            Application.Current.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
            using var discovery = new FakeDiscoveryService();
            var bluetooth = new FakeBluetoothService();
            using var viewModel = new DeviceCommunicationPageViewModel(discovery, new FakeMessageAppService(),
                new FakeChatAttachmentStore(), new FakeChatPlatformService(), new FakeDeviceCommunicationSettings(),
                new FakeToastService(), postToUi: action => action(), bluetooth: bluetooth);
            var page = new DeviceCommunicationPage { DataContext = viewModel };
            var window = new Window { Width = 800, Height = 650, Content = page };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var toggle = page.GetVisualDescendants().OfType<ToggleSwitch>()
                    .Single(control => control.Name == "NearbyDiscoverySwitch");
                var status = page.GetVisualDescendants().OfType<TextBlock>()
                    .Single(control => control.Name == "NearbyDiscoveryStatus");
                Assert.IsTrue(toggle.IsEffectivelyVisible);
                Assert.AreEqual(false, toggle.IsChecked);
                Assert.AreEqual(Lang.Get("lang.kitopia.bluetooth_discovery_disabled"), status.Text);
                window.MouseDown(toggle.TranslatePoint(new Point(12, toggle.Bounds.Height / 2), window)!.Value, MouseButton.Left);
                window.MouseUp(toggle.TranslatePoint(new Point(12, toggle.Bounds.Height / 2), window)!.Value, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(bluetooth.IsEnabled);
                Assert.AreEqual(true, toggle.IsChecked);
                Assert.AreEqual(Lang.Get("lang.kitopia.bluetooth_discovery_starting"), status.Text);
                bluetooth.Status = BluetoothDiscoveryStatus.Searching;
                viewModel.SyncDisplayContext();
                Assert.AreEqual(Lang.Get("lang.kitopia.bluetooth_discovery_searching"), status.Text);
                await viewModel.ToggleBluetoothDiscoveryCommand.ExecuteAsync(null);
                Assert.AreEqual(false, toggle.IsChecked);
                Assert.AreEqual(Lang.Get("lang.kitopia.bluetooth_discovery_disabled"), status.Text);
            }
            finally
            {
                window.Close();
                Application.Current.RequestedThemeVariant = originalTheme;
                Lang.Current.UseLanguage(originalLanguage);
            }
            return true;
        });
    }

    [TestMethod]
    public async Task ChatTransportSelector_FollowsSelectedConversationAndKeepsItsPreference()
    {
        await HeadlessTest.RunAsync(() =>
        {
            using var discovery = new FakeDiscoveryService(
                new DiscoveredDevice { Id = "lan", Ipv4Address = System.Net.IPAddress.Loopback, TcpPort = 53317 },
                new DiscoveredDevice { Id = "dual-1", Ipv4Address = System.Net.IPAddress.Loopback, TcpPort = 53317, HasBluetooth = true },
                new DiscoveredDevice { Id = "dual-2", Ipv4Address = System.Net.IPAddress.Loopback, TcpPort = 53317, HasBluetooth = true });
            using var viewModel = new DeviceCommunicationPageViewModel(discovery, new FakeMessageAppService(),
                new FakeChatAttachmentStore(), new FakeChatPlatformService(), new FakeDeviceCommunicationSettings(),
                new FakeToastService(), postToUi: action => action());
            var page = new DeviceCommunicationPage { DataContext = viewModel };
            var window = new Window { Width = 800, Height = 600, Content = page };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var selector = page.GetVisualDescendants().OfType<ComboBox>()
                    .Single(control => control.Name == "ChatTransportSelector");
                var lan = viewModel.Conversations.Single(item => item.DeviceId == "lan");
                var first = viewModel.Conversations.Single(item => item.DeviceId == "dual-1");
                var second = viewModel.Conversations.Single(item => item.DeviceId == "dual-2");

                viewModel.SelectedConversation = lan;
                Dispatcher.UIThread.RunJobs();
                Assert.IsFalse(selector.IsEffectivelyVisible);

                viewModel.SelectedConversation = first;
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(selector.IsEffectivelyVisible);
                Assert.AreEqual((int)ChatTransportPreference.Automatic, selector.SelectedIndex);
                selector.SelectedIndex = (int)ChatTransportPreference.Bluetooth;
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(ChatTransportPreference.Bluetooth, first.ChatTransportPreference);

                viewModel.SelectedConversation = second;
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual((int)ChatTransportPreference.Automatic, selector.SelectedIndex);
                Assert.AreEqual(ChatTransportPreference.Automatic, second.ChatTransportPreference);

                viewModel.SelectedConversation = first;
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual((int)ChatTransportPreference.Bluetooth, selector.SelectedIndex);
            }
            finally
            {
                window.Close();
            }

            return true;
        });
    }

    [TestMethod]
    [DataRow("zh-CN")]
    [DataRow("en-US")]
    public async Task ConversationCard_TransportChanges_UpdateBadgesAndNetworkDetails(string language)
    {
        await HeadlessTest.RunAsync(() =>
        {
            var originalLanguage = Lang.Current.Language;
            Lang.Current.UseLanguage(language);
            var peer = new DiscoveredDevice { Id = "peer", Name = "Test peer", HasBluetooth = true };
            using var discovery = new FakeDiscoveryService(peer);
            using var viewModel = new DeviceCommunicationPageViewModel(discovery, new FakeMessageAppService(),
                new FakeChatAttachmentStore(), new FakeChatPlatformService(), new FakeDeviceCommunicationSettings(),
                new FakeToastService(), postToUi: action => action());
            var page = new DeviceCommunicationPage { DataContext = viewModel };
            var window = new Window { Width = 800, Height = 650, Content = page };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var card = page.GetVisualDescendants().OfType<ListBoxItem>()
                    .Single(item => item.DataContext is DeviceConversationItem);
                var subtitle = page.FindControl<TextBlock>("ConversationSubtitle")!;
                var bluetooth = Lang.Get("lang.kitopia.chat_transport_bluetooth");
                var lan = Lang.Get("lang.kitopia.chat_transport_local_network");
                var textOnly = Lang.Get("lang.kitopia.bluetooth_text_only");
                var ipv4 = System.Net.IPAddress.Parse("192.0.2.1");
                var ipv6 = System.Net.IPAddress.Parse("2001:db8::1");
                bool HasBadge(string text) => card.GetVisualDescendants().OfType<Label>()
                    .Any(label => label.IsEffectivelyVisible && Equals(label.Content, text));
                bool HasBadgeClass(string text, string color) => card.GetVisualDescendants().OfType<Label>()
                    .Any(label => label.IsEffectivelyVisible && Equals(label.Content, text) && label.Classes.Contains(color));
                bool HasDetail(string text) => card.GetVisualDescendants().OfType<TextBlock>()
                    .Any(block => block.IsEffectivelyVisible && block.Text == text);

                Assert.IsTrue(HasBadge(bluetooth));
                Assert.IsTrue(HasBadgeClass(bluetooth, "Blue"));
                Assert.IsFalse(HasBadge(lan));
                Assert.IsFalse(HasBadge("IPv6"));
                Assert.IsFalse(HasDetail(Lang.Format("lang.kitopia.tcp_port_value", 0)));
                Assert.IsTrue(HasDetail(Lang.Get("lang.kitopia.online")));
                StringAssert.Contains(subtitle.Text!, textOnly);

                peer.Ipv4Address = ipv4;
                peer.Ipv6Address = ipv6;
                Dispatcher.UIThread.RunJobs();
                Assert.IsFalse(HasBadge(lan));
                Assert.IsFalse(HasDetail(ipv4.ToString()));
                Assert.IsFalse(HasDetail(ipv6.ToString()));

                peer.TcpPort = 53317;
                Dispatcher.UIThread.RunJobs();
                var port = Lang.Format("lang.kitopia.tcp_port_value", peer.TcpPort);
                Assert.IsTrue(HasBadge(bluetooth));
                Assert.IsTrue(HasBadgeClass(bluetooth, "Blue"));
                Assert.IsTrue(HasBadge(lan));
                Assert.IsTrue(HasBadgeClass(lan, "Cyan"));
                Assert.IsTrue(HasBadge("IPv6"));
                Assert.IsTrue(HasDetail(ipv4.ToString()));
                Assert.IsTrue(HasDetail(ipv6.ToString()));
                Assert.IsTrue(HasDetail(port));
                StringAssert.Contains(subtitle.Text!, ipv4.ToString());
                StringAssert.Contains(subtitle.Text!, ipv6.ToString());

                var selector = page.GetVisualDescendants().OfType<ComboBox>()
                    .Single(control => control.Name == "ChatTransportSelector");
                selector.SelectedIndex = (int)ChatTransportPreference.Bluetooth;
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(HasBadge(bluetooth));
                Assert.IsTrue(HasBadge(lan));
                Assert.IsFalse(HasDetail(ipv4.ToString()));
                Assert.IsFalse(HasDetail(ipv6.ToString()));
                Assert.IsFalse(HasDetail(port));
                Assert.AreEqual($"{Lang.Get("lang.kitopia.online")} · {textOnly}", subtitle.Text);

                selector.SelectedIndex = (int)ChatTransportPreference.LocalNetwork;
                peer.HasBluetooth = false;
                Dispatcher.UIThread.RunJobs();
                Assert.IsFalse(HasBadge(bluetooth));
                Assert.IsTrue(HasBadge(lan));
                Assert.IsTrue(HasDetail(port));
                StringAssert.Contains(subtitle.Text!, ipv4.ToString());
                StringAssert.Contains(subtitle.Text!, ipv6.ToString());

                peer.HasBluetooth = true;
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(HasBadge(bluetooth));
                discovery.RemoveDevice(peer);
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(HasDetail(Lang.Get("lang.kitopia.offline")));
                Assert.IsFalse(HasBadge(bluetooth));
                Assert.IsFalse(HasBadge(lan));
            }
            finally
            {
                window.Close();
                Lang.Current.UseLanguage(originalLanguage);
            }
            return true;
        });
    }

    [TestMethod]
    public async Task ChatTransportPreference_ManualSelection_IsPassedToTextSend()
    {
        using var discovery = new FakeDiscoveryService(new DiscoveredDevice
        {
            Id = "dual-peer",
            Ipv4Address = System.Net.IPAddress.Loopback,
            TcpPort = 53317,
            HasBluetooth = true
        });
        var messages = new FakeMessageAppService();
        using var viewModel = new DeviceCommunicationPageViewModel(discovery, messages,
            new FakeChatAttachmentStore(), new FakeChatPlatformService(), new FakeDeviceCommunicationSettings(),
            new FakeToastService(), postToUi: action => action());

        Assert.IsTrue(viewModel.CanChooseChatTransport);
        Assert.AreEqual((int)ChatTransportPreference.Automatic, viewModel.ChatTransportPreferenceIndex);
        viewModel.ChatTransportPreferenceIndex = (int)ChatTransportPreference.Bluetooth;
        viewModel.MessageText = "hello";

        await viewModel.SendMessageCommand.ExecuteAsync(null);

        Assert.AreEqual(ChatTransportPreference.Bluetooth, messages.LastChatTransportPreference);
    }

    private sealed class FakeBluetoothService : IBluetoothTextChatService
    {
        public bool IsEnabled { get; private set; }
        public BluetoothDiscoveryStatus Status { get; set; } = BluetoothDiscoveryStatus.Disabled;
        public Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
        {
            IsEnabled = enabled;
            Status = enabled ? BluetoothDiscoveryStatus.Starting : BluetoothDiscoveryStatus.Disabled;
            return Task.CompletedTask;
        }
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
        public Task SendTextAsync(string deviceId, string text, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    [TestMethod]
    public void LegacyCompatibility_EnableAndExternalSettingChange_UpdateAllConversationWarnings()
    {
        using var discovery = new FakeDiscoveryService(
            new DiscoveredDevice { Id = "peer-1", DiscoveryProtocolVersion = new Version(0, 1) },
            new DiscoveredDevice { Id = "peer-2", DiscoveryProtocolVersion = new Version(0, 1) });
        var settings = new FakeDeviceCommunicationSettings { CanEnableLegacyDeviceCompatibility = true };
        using var viewModel = new DeviceCommunicationPageViewModel(discovery, new FakeMessageAppService(),
            new FakeChatAttachmentStore(), new FakeChatPlatformService(), settings, new FakeToastService(), postToUi: action => action());

        Assert.IsTrue(viewModel.Conversations.All(item => item.IsLegacyDevice && item.CanEnableLegacyCompatibility));
        Assert.IsTrue(viewModel.ShowLegacyCompatibilityRequiredPrompt);
        Assert.IsFalse(viewModel.ShowMissingDevicesCompatibilityHint);
        viewModel.Conversations[0].EnableLegacyCompatibilityCommand!.Execute(null);
        Assert.IsTrue(settings.EnableLegacyDeviceCompatibility);
        Assert.IsTrue(viewModel.Conversations.All(item => item.IsLegacyCompatibilityEnabled && !item.CanEnableLegacyCompatibility));
        Assert.IsFalse(viewModel.ShowLegacyCompatibilityRequiredPrompt);
        Assert.IsFalse(viewModel.ShowMissingDevicesCompatibilityHint);
        Assert.IsFalse(viewModel.EnableLegacyCompatibilityCommand.CanExecute(null));

        settings.EnableLegacyDeviceCompatibility = false;
        viewModel.SyncDisplayContext();
        Assert.IsTrue(viewModel.Conversations.All(item => !item.IsLegacyCompatibilityEnabled && item.CanEnableLegacyCompatibility));
        Assert.IsTrue(viewModel.EnableLegacyCompatibilityCommand.CanExecute(null));
    }

    [TestMethod]
    public async Task LegacyCompatibility_UnavailableHost_HidesConfigurationActionsAndKeepsEmptyState()
    {
        await HeadlessTest.RunAsync(() =>
        {
            using var discovery = new FakeDiscoveryService(
                new DiscoveredDevice { Id = "legacy", Name = "Older Windows PC", OperatingSystem = "Windows", DiscoveryProtocolVersion = new Version(0, 1) });
            var settings = new FakeDeviceCommunicationSettings { CanEnableLegacyDeviceCompatibility = false };
            using var viewModel = new DeviceCommunicationPageViewModel(discovery, new FakeMessageAppService(),
                new FakeChatAttachmentStore(), new FakeChatPlatformService(), settings, new FakeToastService(), postToUi: action => action());
            var page = new DeviceCommunicationPage { DataContext = viewModel };
            var window = new Window { Width = 800, Height = 600, Content = page };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                Assert.IsFalse(page.GetVisualDescendants().OfType<HoverFlyoutButton>()
                    .Single(button => button.Name == "MissingDevicesCompatibilityHint").IsEffectivelyVisible);
                var warning = page.GetVisualDescendants().OfType<HoverFlyoutButton>()
                    .Single(button => button.Name == "LegacyDeviceWarning");
                Assert.IsTrue(warning.IsEffectivelyVisible);
                window.MouseMove(warning.TranslatePoint(new Point(10, 10), window)!.Value);
                Dispatcher.UIThread.RunJobs();
                var content = (Control)((Flyout)warning.Flyout!).Content!;
                Assert.IsFalse(content.GetVisualDescendants().OfType<Button>()
                    .Single(button => button.Name == "EnableLegacyCompatibilityButton").IsEffectivelyVisible);
            }
            finally
            {
                window.Close();
            }

            using var emptyDiscovery = new FakeDiscoveryService();
            var emptySettings = new FakeDeviceCommunicationSettings { CanEnableLegacyDeviceCompatibility = false };
            using var emptyViewModel = new DeviceCommunicationPageViewModel(emptyDiscovery, new FakeMessageAppService(),
                new FakeChatAttachmentStore(), new FakeChatPlatformService(), emptySettings, new FakeToastService(), postToUi: action => action());
            var emptyPage = new DeviceCommunicationPage { DataContext = emptyViewModel };
            var emptyWindow = new Window { Width = 800, Height = 600, Content = emptyPage };
            try
            {
                emptyWindow.Show();
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(emptyPage.GetVisualDescendants().OfType<TextBlock>().Any(text =>
                    text.IsEffectivelyVisible && text.Text == Lang.Get("lang.kitopia.no_online_devices")));
                Assert.IsFalse(emptyPage.GetVisualDescendants().OfType<HoverFlyoutButton>()
                    .Any(button => button.Name == "MissingDevicesCompatibilityHint" && button.IsEffectivelyVisible));
            }
            finally
            {
                emptyWindow.Close();
            }

            return true;
        });
    }

    [TestMethod]
    public async Task MissingDevicesCompatibilityHint_ShowsWhenNoLegacyPeerIsKnown()
    {
        await HeadlessTest.RunAsync(() =>
        {
            using var discovery = new FakeDiscoveryService();
            var settings = new FakeDeviceCommunicationSettings { CanEnableLegacyDeviceCompatibility = true };
            using var viewModel = new DeviceCommunicationPageViewModel(discovery, new FakeMessageAppService(),
                new FakeChatAttachmentStore(), new FakeChatPlatformService(), settings, new FakeToastService(), postToUi: action => action());
            var page = new DeviceCommunicationPage { DataContext = viewModel };
            var window = new Window { Width = 800, Height = 600, Content = page };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var hint = page.GetVisualDescendants().OfType<HoverFlyoutButton>()
                    .Single(button => button.Name == "MissingDevicesCompatibilityHint");
                Assert.IsTrue(hint.IsEffectivelyVisible);
                window.MouseMove(hint.TranslatePoint(new Point(10, 10), window)!.Value);
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(hint.Flyout!.IsOpen);
                var content = (Control)((Flyout)hint.Flyout).Content!;
                Assert.IsTrue(content.GetVisualDescendants().OfType<TextBlock>().Any(text =>
                    text.Text == Lang.Get("lang.kitopia.legacy_device_compatibility_required")));
                Assert.IsTrue(content.GetVisualDescendants().OfType<Button>()
                    .Single(button => button.Name == "EnableLegacyCompatibilityHintButton").IsEffectivelyVisible);
            }
            finally
            {
                window.Close();
            }

            return true;
        });
    }

    [TestMethod]
    [DataRow("zh-CN", false)]
    [DataRow("en-US", true)]
    public async Task LegacyDeviceWarning_HoverAndEnable_ShowDetailsAndUpdateCompatibility(string language, bool dark)
    {
        await HeadlessTest.RunAsync(async () =>
        {
            var originalLanguage = Lang.Current.Language;
            Lang.Current.UseLanguage(language);
            Application.Current!.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
            using var discovery = new FakeDiscoveryService(
                new DiscoveredDevice { Id = "legacy", Name = "Older Windows PC", OperatingSystem = "Windows", DiscoveryProtocolVersion = new Version(0, 1) },
                new DiscoveredDevice { Id = "current", Name = "Current Windows PC", OperatingSystem = "Windows", DiscoveryProtocolVersion = DeviceDiscoveryService.CurrentProtocolVersion },
                new DiscoveredDevice { Id = "unknown", Name = "Unknown version" });
            var settings = new FakeDeviceCommunicationSettings { CanEnableLegacyDeviceCompatibility = true };
            using var viewModel = new DeviceCommunicationPageViewModel(discovery, new FakeMessageAppService(),
                new FakeChatAttachmentStore(), new FakeChatPlatformService(), settings, new FakeToastService(), postToUi: action => action());
            var page = new DeviceCommunicationPage { DataContext = viewModel };
            var window = new Window { Width = 1000, Height = 760, Content = page };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var requiredPrompt = page.GetVisualDescendants().OfType<TextBlock>()
                    .Single(text => text.Text == Lang.Get("lang.kitopia.legacy_device_compatibility_prompt"));
                Assert.IsTrue(requiredPrompt.IsEffectivelyVisible);
                var footerEnableButton = page.GetVisualDescendants().OfType<Button>()
                    .Single(button => button.Name == "EnableLegacyCompatibilityFooterButton");
                Assert.IsTrue(footerEnableButton.IsEffectivelyVisible);
                Assert.IsNotNull(footerEnableButton.Command);
                Assert.IsFalse(page.GetVisualDescendants().OfType<HoverFlyoutButton>()
                    .Single(button => button.Name == "MissingDevicesCompatibilityHint").IsEffectivelyVisible);

                var indicators = page.GetVisualDescendants().OfType<Button>().Where(button => button.Name == "LegacyDeviceWarning").ToArray();
                Assert.AreEqual(3, indicators.Length);
                var indicator = indicators.Single(button => button.IsEffectivelyVisible);
                var indicatorContainer = indicator.GetVisualParent() as StackPanel;
                Assert.IsNotNull(indicatorContainer);
                Assert.AreEqual(2, Grid.GetRow(indicatorContainer));
                Assert.AreEqual(1, Grid.GetColumn(indicatorContainer));
                var openedCount = 0;
                var closedCount = 0;
                indicator.Flyout!.Opened += (_, _) => openedCount++;
                indicator.Flyout.Closed += (_, _) => closedCount++;
                window.MouseMove(indicator.TranslatePoint(new Point(14, 14), window)!.Value);
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(indicator.Flyout!.IsOpen);
                await Task.Delay(400);
                Assert.IsTrue(indicator.Flyout.IsOpen, "A stationary pointer over the indicator must keep its card open.");
                for (var index = 0; index < 5; index++)
                {
                    window.MouseMove(indicator.TranslatePoint(new Point(14 + index % 2, 14), window)!.Value);
                    await Task.Delay(100);
                }
                Assert.IsTrue(indicator.IsPointerOver);
                Assert.IsTrue(indicator.Flyout.IsOpen);
                Assert.AreEqual(1, openedCount, "Small pointer movements over the indicator must not reopen the card.");
                Assert.AreEqual(0, closedCount);
                window.MouseMove(new Point(window.Width - 16, window.Height - 16));
                await Task.Delay(350);
                Assert.IsFalse(indicator.Flyout.IsOpen, "Leaving the indicator without entering the card must dismiss it.");
                window.MouseMove(indicator.TranslatePoint(new Point(14, 14), window)!.Value);
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(indicator.Flyout.IsOpen);
                var content = (Control)((Flyout)indicator.Flyout).Content!;
                var card = (HeaderedContentControl)content;
                Assert.AreEqual(page.FindResource("KitopiaWarningCard"), card.Theme);
                Assert.AreEqual(page.FindResource("KitopiaWarningIndicatorButton"), indicator.Theme);
                Assert.AreEqual(page.FindResource(window.ActualThemeVariant, "KitopiaBadgeWarningBackground"), card.Background);
                Assert.AreEqual(page.FindResource(window.ActualThemeVariant, "KitopiaBadgeWarningBorder"), card.BorderBrush);
                Assert.AreEqual(page.FindResource(window.ActualThemeVariant, "KitopiaBadgeWarningForeground"),
                    content.GetVisualDescendants().OfType<PathIcon>().Single().Foreground);
                var enableButton = content.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "EnableLegacyCompatibilityButton");
                Assert.IsTrue(enableButton.IsEffectivelyVisible);
                Assert.IsNotNull(enableButton.Command);
                Assert.AreEqual(StandardCursorType.Arrow.ToString(), card.Cursor?.ToString());
                Assert.IsTrue(content.GetVisualDescendants().OfType<TextBlock>()
                    .Where(text => !text.GetVisualAncestors().OfType<Button>().Any()).All(text =>
                    text.Cursor?.ToString() == StandardCursorType.Arrow.ToString()));
                Assert.AreEqual(StandardCursorType.Hand.ToString(), enableButton.Cursor?.ToString());
                Assert.IsTrue(content.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == Lang.Format(
                    "lang.kitopia.legacy_device_protocol_details", new Version(0, 1), DeviceDiscoveryService.CurrentProtocolVersion)));

                var popup = TopLevel.GetTopLevel(enableButton)!;
                popup.UpdateLayout();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                var cardPosition = enableButton.TranslatePoint(new Point(10, 10), popup)!.Value;
                popup.MouseMove(cardPosition);
                Assert.IsTrue(card.IsPointerOver,
                    $"Root: {popup.GetType().Name}; Position: {cardPosition}; Hit: {popup.GetVisualAt(cardPosition)}; Open: {indicator.Flyout.IsOpen}");
                await Task.Delay(350);
                Assert.IsTrue(indicator.Flyout.IsOpen, "Moving onto the card must keep its button accessible.");

                popup.MouseMove(new Point(-20, -20));
                window.MouseMove(new Point(window.Width - 16, window.Height - 16));
                await Task.Delay(350);
                Assert.IsFalse(indicator.Flyout.IsOpen, "Leaving both the indicator and the card must close it without a click.");

                window.MouseMove(indicator.TranslatePoint(new Point(14, 14), window)!.Value);
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(indicator.Flyout.IsOpen, "The card must reopen after automatic dismissal.");
                popup = TopLevel.GetTopLevel(enableButton)!;
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();

                var position = enableButton.TranslatePoint(new Point(enableButton.Bounds.Width / 2, enableButton.Bounds.Height / 2), popup)!.Value;
                popup.MouseMove(position);
                popup.MouseDown(position, MouseButton.Left);
                popup.MouseUp(position, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(settings.EnableLegacyDeviceCompatibility);
                Assert.IsFalse(viewModel.CanEnableLegacyDeviceCompatibility);
                await Task.Delay(50);
                Dispatcher.UIThread.RunJobs();
                Assert.IsFalse(enableButton.IsVisible);
                Assert.IsFalse(footerEnableButton.IsVisible);

                Assert.IsTrue(content.GetVisualDescendants().OfType<TextBlock>().Any(text => text.IsEffectivelyVisible &&
                    text.Text == Lang.Get("lang.kitopia.legacy_device_compatibility_enabled")));
                window.Content = null;
                Dispatcher.UIThread.RunJobs();
                Assert.IsFalse(indicator.Flyout.IsOpen, "Removing the page must close its hover card.");
            }
            finally
            {
                window.Close();
                Lang.Current.UseLanguage(originalLanguage);
            }
            return true;
        });
    }

    [TestMethod]
    [DataRow("eof", false, "zh-CN", "chat_send_connection_closed")]
    [DataRow("eof", true, "zh-CN", "chat_send_connection_closed")]
    [DataRow("reset", false, "zh-CN", "chat_send_connection_closed")]
    [DataRow("reset", true, "zh-CN", "chat_send_connection_closed")]
    [DataRow("refused", false, "zh-CN", "chat_send_device_unavailable")]
    [DataRow("unreachable", false, "zh-CN", "chat_send_network_unavailable")]
    [DataRow("timeout", false, "zh-CN", "chat_send_timed_out")]
    [DataRow("socket-timeout", false, "zh-CN", "chat_send_timed_out")]
    [DataRow("authentication", false, "zh-CN", "chat_send_authentication_failed")]
    [DataRow("unknown", false, "zh-CN", "chat_send_failed_retry")]
    [DataRow("eof", false, "en-US", "chat_send_connection_closed")]
    [DataRow("timeout", false, "en-US", "chat_send_timed_out")]
    public async Task SendMessage_Fails_ShowsLocalizedActionableError(
        string failure, bool compatibilityEnabled, string language, string expectedKey)
    {
        var originalLanguage = Lang.Current.Language;
        Lang.Current.UseLanguage(language);
        try
        {
            const string rawError = "RAW TRANSPORT ERROR";
            Exception exception = failure switch
            {
                "eof" => new IOException(rawError),
                "reset" => new IOException(rawError, new SocketException((int)SocketError.ConnectionReset)),
                "refused" => new SocketException((int)SocketError.ConnectionRefused),
                "unreachable" => new SocketException((int)SocketError.HostUnreachable),
                "timeout" => new TimeoutException(rawError),
                "socket-timeout" => new IOException(rawError, new SocketException((int)SocketError.TimedOut)),
                "authentication" => new AuthenticationException(rawError, new System.ComponentModel.Win32Exception()),
                _ => new InvalidOperationException(rawError)
            };
            using var discovery = new FakeDiscoveryService();
            var notifications = new FakeToastService();
            using var viewModel = new DeviceCommunicationPageViewModel(discovery,
                new FakeMessageAppService { SendException = exception },
                new FakeChatAttachmentStore(), new FakeChatPlatformService(),
                new FakeDeviceCommunicationSettings { EnableLegacyDeviceCompatibility = compatibilityEnabled },
                notifications, postToUi: action => action());
            viewModel.SelectedConversation = new DeviceConversationItem("peer-1");
            viewModel.MessageText = "hello";

            await viewModel.SendMessageCommand.ExecuteAsync(null);

            var notification = await notifications.NotificationShown.Task.WaitAsync(TimeSpan.FromSeconds(2));
            StringAssert.Contains(notification.Text, Lang.Get("lang.kitopia." + expectedKey));
            Assert.DoesNotContain(rawError, notification.Text);
            Assert.AreEqual(!compatibilityEnabled && expectedKey == "chat_send_connection_closed",
                notification.Text.Contains(Lang.Get("lang.kitopia.chat_send_legacy_compatibility_hint"), StringComparison.Ordinal));
            var message = (DeviceChatMessageItem)viewModel.SelectedConversation.Messages.Single();
            Assert.IsTrue(message.IsFailed);
            Assert.IsFalse(message.IsPending);
        }
        finally
        {
            Lang.Current.UseLanguage(originalLanguage);
        }
    }

    [TestMethod]
    public Task MirroredDiscovery_IgnoresHeartbeatForChatAndReordersOnlyOnRename() => HeadlessTest.RunAsync(() =>
    {
        var device = new DiscoveredDevice { Id = "peer-1", Name = "Phone" };
        using var discovery = new FakeDiscoveryService(device, new DiscoveredDevice { Id = "peer-2", Name = "Tablet" });
        using var mirror = new UiThreadDeviceDiscoveryService(discovery);
        var updates = 0;
        using var chat = new DeviceCommunicationPageViewModel(mirror, new FakeMessageAppService(),
            new FakeChatAttachmentStore(), new FakeChatPlatformService(), new FakeDeviceCommunicationSettings(),
            new FakeToastService(), postToUi: action => { updates++; action(); });
        var selected = chat.Conversations[0];
        var moves = 0;
        chat.Conversations.CollectionChanged += (_, _) => moves++;
        device.LastSeen = DateTime.UtcNow;
        device.BluetoothLastSeenUtc = device.LastSeen;
        Dispatcher.UIThread.RunJobs();
        Assert.AreEqual(device.LastSeen, selected.Device!.LastSeen);
        Assert.AreEqual(device.BluetoothLastSeenUtc, selected.Device.BluetoothLastSeenUtc);
        Assert.AreEqual(0, updates);

        device.Ipv4Address = System.Net.IPAddress.Loopback;
        device.TcpPort = 53317;
        device.HasBluetooth = true;
        Dispatcher.UIThread.RunJobs();
        Assert.AreEqual(3, updates, "Derived property notifications must not schedule additional chat updates.");
        Assert.IsTrue(chat.CanSendFiles);
        Assert.IsTrue(chat.CanChooseChatTransport);
        Assert.AreEqual(0, moves);

        device.CustomName = "Zebra";
        Dispatcher.UIThread.RunJobs();
        Assert.AreEqual(4, updates);
        Assert.AreSame(selected, chat.SelectedConversation);
        Assert.AreSame(selected, chat.Conversations[1]);
        Assert.AreEqual(device.DisplayName, chat.CurrentConversationTitle);
        Assert.AreEqual(1, moves);
    });

    [TestMethod]
    public void RefreshCurrentConversationView_NotifiesMessageBindingsAndRequestsVisualRebuild()
    {
        using var viewModel = new DeviceCommunicationPageViewModel(
            new FakeDiscoveryService(),
            new FakeMessageAppService(),
            new FakeChatAttachmentStore(),
            new FakeChatPlatformService(),
            new FakeDeviceCommunicationSettings(),
            new FakeToastService(),
            postToUi: action => action());
        viewModel.SelectedConversation = new DeviceConversationItem("peer-1");
        var initialVersion = viewModel.MessageViewRefreshVersion;
        var properties = new List<string?>();
        viewModel.PropertyChanged += (_, args) => properties.Add(args.PropertyName);

        viewModel.RefreshCurrentConversationView();

        Assert.AreEqual(initialVersion + 1, viewModel.MessageViewRefreshVersion);
        CollectionAssert.Contains(properties, nameof(DeviceCommunicationPageViewModel.CurrentMessages));
        CollectionAssert.Contains(properties, nameof(DeviceCommunicationPageViewModel.MessageListVersion));
        CollectionAssert.Contains(properties, nameof(DeviceCommunicationPageViewModel.MessageViewRefreshVersion));
    }

    [TestMethod]
    public async Task MainViewModel_StartAsync_RefreshesCurrentConversationView()
    {
        using var chat = new DeviceCommunicationPageViewModel(
            new FakeDiscoveryService(),
            new FakeMessageAppService(),
            new FakeChatAttachmentStore(),
            new FakeChatPlatformService(),
            new FakeDeviceCommunicationSettings(),
            new FakeToastService(),
            postToUi: action => action());
        chat.SelectedConversation = new DeviceConversationItem("peer-1");
        var host = new MobileDeviceCommunicationHost(
            new FakeCommunicationRuntime(),
            new FakeDiscoveryService());
        var viewModel = new MainViewModel(chat, host);
        var properties = new List<string?>();
        chat.PropertyChanged += (_, args) => properties.Add(args.PropertyName);

        await viewModel.StartAsync();

        CollectionAssert.Contains(properties, nameof(DeviceCommunicationPageViewModel.CurrentMessages));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void IncomingBacklog_AfterDiscoveryExpired_RetainsOfflineConversationAndReattaches(bool autoSelect)
    {
        using var discovery = new FakeDiscoveryService();
        var transferId = Guid.NewGuid();
        var messages = new FakeMessageAppService(incomingEvents:
        [
            DeviceMessageEventFactory.FromMessage(new TextChatMessage("peer-1", "before opening")),
            DeviceMessageEventFactory.FromMessage(new ImageChatMessage("peer-1", Guid.NewGuid(), 20, "image/png", true)),
            FileEvent(transferId, FileTransferStatus.WaitingForAccept),
            FileEvent(transferId, FileTransferStatus.Completed)
        ]);
        using var viewModel = new DeviceCommunicationPageViewModel(discovery, messages,
            new FakeChatAttachmentStore(), new FakeChatPlatformService { DisplayContext = new(false, false) },
            new FakeDeviceCommunicationSettings(), new FakeToastService(incomingMessagesHandledExternally: true),
            autoSelectFirstConversation: autoSelect, postToUi: action => action());

        var conversation = viewModel.Conversations.Single();
        Assert.AreEqual(autoSelect, viewModel.HasConversationSelected);
        Assert.IsTrue(viewModel.HasConversations);
        Assert.IsFalse(conversation.IsOnline);
        Assert.IsNull(conversation.Device);
        Assert.AreEqual(0, discovery.Devices.Count);
        Assert.AreEqual(3, conversation.UnreadCount);
        Assert.HasCount(3, conversation.Messages);
        Assert.AreEqual("before opening", ((DeviceChatMessageItem)conversation.Messages[0]).Text);
        Assert.AreEqual(FileTransferStatus.Completed, ((FileChatMessageItem)conversation.Messages[2]).Status);
        viewModel.SelectedConversation = conversation;
        viewModel.MessageText = "reply";
        Assert.IsFalse(viewModel.SendMessageCommand.CanExecute(null));
        Assert.IsFalse(viewModel.CanSendFiles);

        var peer = new DiscoveredDevice { Id = "peer-1", Name = "Phone", HasBluetooth = true,
            Ipv4Address = System.Net.IPAddress.Loopback, TcpPort = 53317 };
        discovery.AddDevice(peer);
        Assert.AreSame(conversation, viewModel.Conversations.Single());
        Assert.AreEqual("Phone", conversation.DisplayName);
        Assert.IsTrue(viewModel.SendMessageCommand.CanExecute(null));
        Assert.IsTrue(viewModel.CanSendFiles);
        discovery.RemoveDevice(peer);
        Assert.IsFalse(conversation.IsOnline);
        Assert.IsFalse(conversation.HasBluetooth);
        Assert.IsFalse(conversation.HasLocalNetworkEndpoint);
        Assert.IsNull(conversation.Device);
        Assert.AreSame(conversation, viewModel.SelectedConversation);
        Assert.HasCount(3, conversation.Messages);
        Assert.AreEqual(3, conversation.UnreadCount);
    }

    [TestMethod]
    public void IncomingBacklog_RequestedOfflineSender_SelectsConversationWithoutAddingDiscoveryEntry()
    {
        using var discovery = new FakeDiscoveryService(new DiscoveredDevice { Id = "other" });
        var messages = new FakeMessageAppService(FileEvent(Guid.NewGuid(), FileTransferStatus.WaitingForAccept));
        messages.RequestOpenConversation("peer-1");
        using var viewModel = new DeviceCommunicationPageViewModel(discovery, messages,
            new FakeChatAttachmentStore(), new FakeChatPlatformService(), new FakeDeviceCommunicationSettings(),
            new FakeToastService(), postToUi: action => action());

        Assert.AreEqual("peer-1", viewModel.SelectedConversation?.DeviceId);
        Assert.IsNull(messages.GetRequestedConversationId());
        Assert.IsFalse(viewModel.SelectedConversation!.IsOnline);
        var offer = (FileChatMessageItem)viewModel.CurrentMessages.Single();
        Assert.IsFalse(viewModel.AcceptIncomingOfferCommand.CanExecute(offer));
        Assert.AreEqual("other", discovery.Devices.Single().Id);
        discovery.AddDevice(new DiscoveredDevice { Id = "peer-1", Ipv4Address = System.Net.IPAddress.Loopback, TcpPort = 53317 });
        Assert.IsTrue(viewModel.AcceptIncomingOfferCommand.CanExecute(offer));
    }

    [TestMethod]
    public async Task IncomingMessage_ForBackgroundConversation_ShowsNotification()
    {
        var notificationService = new FakeToastService();
        var incomingEvent = new ChatMessageReceivedEvent(
            new TextChatMessage("peer-1", "hello"),
            null,
            "peer-1",
            DateTimeOffset.UtcNow);
        using var viewModel = new DeviceCommunicationPageViewModel(
            new FakeDiscoveryService(new DiscoveredDevice { Id = "peer-1", Name = "Phone" }),
            new FakeMessageAppService(incomingEvent, IncomingMessageDisplayMode.NotifyByToast),
            new FakeChatAttachmentStore(),
            new FakeChatPlatformService(),
            new FakeDeviceCommunicationSettings(),
            notificationService,
            autoSelectFirstConversation: false,
            postToUi: action => action());

        var notification = await notificationService.NotificationShown.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.AreEqual("Phone", notification.Header);
        Assert.AreEqual("hello", notification.Text);
        Assert.AreEqual(1, viewModel.Conversations.Single().UnreadCount);
    }

    [TestMethod]
    public void IncomingMessage_WhenRuntimeHandlesNotifications_DoesNotShowDuplicate()
    {
        var notificationService = new FakeToastService(incomingMessagesHandledExternally: true);
        var incomingEvent = new ChatMessageReceivedEvent(
            new TextChatMessage("peer-1", "hello"),
            null,
            "peer-1",
            DateTimeOffset.UtcNow);
        using var viewModel = new DeviceCommunicationPageViewModel(
            new FakeDiscoveryService(new DiscoveredDevice { Id = "peer-1", Name = "Phone" }),
            new FakeMessageAppService(incomingEvent, IncomingMessageDisplayMode.NotifyByToast),
            new FakeChatAttachmentStore(),
            new FakeChatPlatformService(),
            new FakeDeviceCommunicationSettings(),
            notificationService,
            autoSelectFirstConversation: false,
            postToUi: action => action());

        Assert.AreEqual(1, viewModel.Conversations.Single().UnreadCount);
        Assert.AreEqual(0, notificationService.ShowCount);
    }

    [TestMethod]
    [DataRow("text")]
    [DataRow("image")]
    [DataRow("file")]
    public async Task IncomingMessage_WindowActivatedBeforeContextTimer_KeepsCurrentConversationRead(string kind)
    {
        using var discovery = new FakeDiscoveryService(new DiscoveredDevice { Id = "peer-1", Name = "Phone" });
        var messages = new FakeMessageAppService();
        var platform = new FakeChatPlatformService { DisplayContext = new(false, true) };
        var notifications = new FakeToastService();
        var processed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var viewModel = new DeviceCommunicationPageViewModel(discovery, messages,
            new FakeChatAttachmentStore(), platform, new FakeDeviceCommunicationSettings(), notifications,
            postToUi: action => { action(); processed.TrySetResult(); });
        var conversation = viewModel.Conversations.Single();
        conversation.UnreadCount = 2;
        Assert.AreEqual(IncomingMessageDisplayMode.NotifyByToast, messages.ResolveIncomingDisplayMode("peer-1"));

        platform.DisplayContext = new(true, true);
        var timestamp = DateTimeOffset.UtcNow;
        DeviceMessageEvent incoming = kind switch
        {
            "image" => new ChatMessageReceivedEvent(new ImageChatMessage("peer-1", Guid.NewGuid(), 100, "image/png", true),
                null, "peer-1", timestamp),
            "file" => FileEvent(Guid.NewGuid(), FileTransferStatus.WaitingForAccept),
            _ => new ChatMessageReceivedEvent(new TextChatMessage("peer-1", "hello"), null, "peer-1", timestamp)
        };
        await messages.Events.Writer.WriteAsync(incoming);
        await processed.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.HasCount(1, conversation.Messages);
        Assert.AreEqual(0, conversation.UnreadCount);
        Assert.IsFalse(conversation.HasUnread);
        Assert.AreEqual(0, notifications.ShowCount);
        Assert.AreEqual(IncomingMessageDisplayMode.ShowInCurrentConversation, messages.ResolveIncomingDisplayMode("peer-1"));
    }

    [TestMethod]
    [DataRow(false, true)]
    [DataRow(true, false)]
    public async Task IncomingMessage_WindowDeactivatedOrPageClosedBeforeContextTimer_IncrementsUnread(bool active, bool chatOpen)
    {
        using var discovery = new FakeDiscoveryService(new DiscoveredDevice { Id = "peer-1", Name = "Phone" });
        var messages = new FakeMessageAppService();
        var platform = new FakeChatPlatformService();
        var notifications = new FakeToastService();
        var processed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var viewModel = new DeviceCommunicationPageViewModel(discovery, messages,
            new FakeChatAttachmentStore(), platform, new FakeDeviceCommunicationSettings(), notifications,
            postToUi: action => { action(); processed.TrySetResult(); });
        Assert.AreEqual(IncomingMessageDisplayMode.ShowInCurrentConversation, messages.ResolveIncomingDisplayMode("peer-1"));

        platform.DisplayContext = new(active, chatOpen);
        await messages.Events.Writer.WriteAsync(new ChatMessageReceivedEvent(new TextChatMessage("peer-1", "hello"),
            null, "peer-1", DateTimeOffset.UtcNow));
        await processed.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.AreEqual(1, viewModel.Conversations.Single().UnreadCount);
        Assert.AreEqual(1, notifications.ShowCount);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void DisplayContext_ReturnToConversation_ClearsOnlySelectedUnread(bool refreshView)
    {
        using var discovery = new FakeDiscoveryService(new DiscoveredDevice { Id = "peer-1", Name = "Phone" },
            new DiscoveredDevice { Id = "peer-2", Name = "Tablet" });
        var platform = new FakeChatPlatformService { DisplayContext = new(false, true) };
        using var viewModel = new DeviceCommunicationPageViewModel(discovery, new FakeMessageAppService(),
            new FakeChatAttachmentStore(), platform, new FakeDeviceCommunicationSettings(), new FakeToastService(),
            postToUi: action => action());
        var first = viewModel.Conversations.Single(value => value.DeviceId == "peer-1");
        var second = viewModel.Conversations.Single(value => value.DeviceId == "peer-2");
        first.UnreadCount = 2;
        second.UnreadCount = 3;
        viewModel.SelectedConversation = second;
        Assert.AreEqual(3, second.UnreadCount);

        platform.DisplayContext = new(true, true);
        if (refreshView) viewModel.RefreshCurrentConversationView();
        else viewModel.SyncDisplayContext();

        Assert.AreEqual(2, first.UnreadCount);
        Assert.AreEqual(0, second.UnreadCount);
        viewModel.SelectedConversation = first;
        Assert.AreEqual(0, first.UnreadCount);
    }

    [TestMethod]
    public void IncomingMessages_OtherDeviceWhileChatOpen_CountsOnlyOtherConversation()
    {
        using var discovery = new FakeDiscoveryService(new DiscoveredDevice { Id = "peer-1", Name = "Phone" },
            new DiscoveredDevice { Id = "peer-2", Name = "Tablet" });
        var timestamp = DateTimeOffset.UtcNow;
        var events = new DeviceMessageEvent[]
        {
            new ChatMessageReceivedEvent(new TextChatMessage("peer-1", "read"), null, "peer-1", timestamp),
            new ChatMessageReceivedEvent(new TextChatMessage("peer-2", "unread"), null, "peer-2", timestamp),
            new ChatMessageReceivedEvent(new ImageChatMessage("peer-2", Guid.NewGuid(), 100, "image/png", true),
                null, "peer-2", timestamp),
            FileEvent(Guid.NewGuid(), FileTransferStatus.WaitingForAccept) with { ConversationId = "peer-2" }
        };
        var notifications = new FakeToastService();
        using var viewModel = new DeviceCommunicationPageViewModel(discovery, new FakeMessageAppService(incomingEvents: events),
            new FakeChatAttachmentStore(), new FakeChatPlatformService(), new FakeDeviceCommunicationSettings(), notifications,
            postToUi: action => action());

        Assert.AreEqual("peer-1", viewModel.SelectedConversation?.DeviceId);
        Assert.AreEqual(0, viewModel.Conversations.Single(value => value.DeviceId == "peer-1").UnreadCount);
        Assert.AreEqual(3, viewModel.Conversations.Single(value => value.DeviceId == "peer-2").UnreadCount);
        Assert.AreEqual(3, notifications.ShowCount);
    }

    [TestMethod]
    public void IncomingFile_ProgressAndCompletion_KeepOneUnreadMessage()
    {
        using var discovery = new FakeDiscoveryService(new DiscoveredDevice { Id = "peer-1", Name = "Phone" });
        var transferId = Guid.NewGuid();
        var events = new[]
        {
            FileEvent(transferId, FileTransferStatus.WaitingForAccept),
            FileEvent(transferId, FileTransferStatus.Accepted),
            FileEvent(transferId, FileTransferStatus.InProgress),
            FileEvent(transferId, FileTransferStatus.Completed)
        };
        var notifications = new FakeToastService();
        using var viewModel = new DeviceCommunicationPageViewModel(discovery, new FakeMessageAppService(incomingEvents: events),
            new FakeChatAttachmentStore(), new FakeChatPlatformService { DisplayContext = new(false, true) },
            new FakeDeviceCommunicationSettings(), notifications, postToUi: action => action());

        var conversation = viewModel.Conversations.Single();
        Assert.HasCount(1, conversation.Messages);
        Assert.AreEqual(1, conversation.UnreadCount);
        Assert.AreEqual(1, notifications.ShowCount);
    }

    [TestMethod]
    public Task Navigation_SkippedChatDoesNotReadIncomingMessage() =>
        HeadlessTest.RunAsync(async () =>
        {
            using var lifetime = HeadlessTest.ApprovalLifetime;
            ConfigManger.Configs = new() { ["KitopiaConfig"] = new KitopiaConfig { hasCompletedFirstRunSetup = true } };
            using var discovery = new FakeDiscoveryService(new DiscoveredDevice { Id = "peer-1", Name = "Phone" });
            var messages = new FakeMessageAppService();
            var notifications = new FakeToastService();
            var delivery = new TaskCompletionSource<Action>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var chat = new DeviceCommunicationPageViewModel(discovery, messages, new FakeChatAttachmentStore(),
                new DesktopChatPlatformService(), new FakeDeviceCommunicationSettings(), notifications,
                postToUi: action => delivery.TrySetResult(action));
            using var services = new ServiceCollection().AddKeyedSingleton<UserControl>("HomePage", new UserControl())
                .AddKeyedTransient<UserControl>("DeviceChatPage", (_, _) => new DeviceCommunicationPage { DataContext = chat })
                .BuildServiceProvider();
            ServiceManager.Services = services;
            var navigation = new NavigationService();
            var main = new Kitopia.Desktop.Windows.MainWindow(() => new MainWindowViewModel(navigation, messageAppService: messages))
                { WindowState = WindowState.Normal };
            lifetime.MainWindow = main;
            main.CancelFirstAutoHide();
            try
            {
                main.Show();
                main.Activate();
                navigation.Navigate("device/chat");
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(IncomingMessageDisplayMode.ShowInCurrentConversation, messages.ResolveIncomingDisplayMode("peer-1"));
                navigation.Navigate("home");
                Dispatcher.UIThread.RunJobs();
                await messages.Events.Writer.WriteAsync(new ChatMessageReceivedEvent(new TextChatMessage("peer-1", "hello"),
                    null, "peer-1", DateTimeOffset.UtcNow));
                var deliver = await delivery.Task.WaitAsync(TimeSpan.FromSeconds(2));
                navigation.Navigate("device/chat");
                deliver();
                navigation.Navigate("home");
                Dispatcher.UIThread.RunJobs();
                var conversation = chat.Conversations.Single();
                Assert.AreEqual(1, conversation.UnreadCount);
                Assert.AreEqual(1, notifications.ShowCount);
                navigation.Navigate("device/chat");
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(0, conversation.UnreadCount);
            }
            finally
            {
                main.Closing += (_, args) => args.Cancel = false;
                main.Close();
            }
        }, HeadlessTest.Profile.Approval);

    [TestMethod]
    public void NavigateToChat_PagePublishesDisplayContext_PreservesCurrentConversation()
    {
        var messages = new FakeMessageAppService();
        var navigation = new NavigationService();
        var main = new MainWindowViewModel(navigation, messageAppService: messages);
        main.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(main.Content) && Equals(main.Content, "device/chat"))
                messages.UpdateDisplayContext(true, true, "peer-1");
        };

        navigation.Navigate("device/chat");

        Assert.AreEqual(IncomingMessageDisplayMode.ShowInCurrentConversation, messages.ResolveIncomingDisplayMode("peer-1"));
        Assert.AreEqual(IncomingMessageDisplayMode.NotifyByToast, messages.ResolveIncomingDisplayMode("peer-2"));
        navigation.Navigate("home");
        Assert.AreEqual(IncomingMessageDisplayMode.NotifyByToast, messages.ResolveIncomingDisplayMode("peer-1"));
    }

    [TestMethod]
    public async Task DesktopNavigation_ReopeningChatRetainsMessagesAndReceivesTransferUpdatesWhileAway()
    {
        await HeadlessTest.RunAsync(async () =>
        {
            var previousServices = ServiceManager.Services;
            var previousConfigs = ConfigManger.Configs;
            var previousDiagnostics = DeviceCommunicationDiagnostics.Current;
            var window = new Window { Width = 900, Height = 700 };
            var configureServices = typeof(Kitopia.Desktop.App).Assembly.GetType("Kitopia.Desktop.Program")!
                .GetMethod("ConfigureServices", BindingFlags.NonPublic | BindingFlags.Static)!;
            await using var services = (ServiceProvider)configureServices.Invoke(null, null)!;
            try
            {
                ServiceManager.Services = services;
                ConfigManger.Configs = new Dictionary<string, ConfigBase> { ["KitopiaConfig"] = new KitopiaConfig() };
                var discovery = services.GetRequiredService<DeviceDiscoveryService>();
                var peer = CreateBluetoothAnnouncement();
                Assert.IsTrue(discovery.UpsertBluetoothDevice(peer));
                var buffer = services.GetRequiredService<IncomingMessageBuffer>();
                var locator = new ViewLocator();
                var navigation = new NavigationService();
                navigation.PageNavigated += route => window.Content = locator.Convert(
                    route, typeof(UserControl), null, CultureInfo.InvariantCulture);

                window.Show();
                navigation.Navigate("device/chat");
                Dispatcher.UIThread.RunJobs();
                var firstPage = (DeviceCommunicationPage)window.Content!;
                var viewModel = (DeviceCommunicationPageViewModel)firstPage.DataContext!;
                var conversation = viewModel.SelectedConversation!;
                var before = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var after = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                conversation.Messages.CollectionChanged += (_, _) =>
                {
                    if (conversation.Messages.Count == 2) before.TrySetResult();
                    if (conversation.Messages.Count == 3) after.TrySetResult();
                };
                var transferId = Guid.NewGuid();
                await buffer.PublishAsync(new TextChatMessage(peer.PublicKey, "before navigation"));
                await buffer.PublishEventAsync(FileEvent(transferId, FileTransferStatus.WaitingForAccept) with
                {
                    ConversationId = peer.PublicKey
                });
                await before.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var file = (FileChatMessageItem)conversation.Messages[1];

                navigation.Navigate("home");
                Dispatcher.UIThread.RunJobs();
                Assert.IsFalse(firstPage.IsLoaded);
                Assert.IsNull(firstPage.FindControl<ItemsControl>("ConversationItemsControl")!.ItemsSource);
                await buffer.PublishEventAsync(FileEvent(transferId, FileTransferStatus.Completed) with
                {
                    ConversationId = peer.PublicKey
                });
                await buffer.PublishAsync(new TextChatMessage(peer.PublicKey, "while away"));
                await after.Task.WaitAsync(TimeSpan.FromSeconds(5));

                navigation.Navigate("device/chat");
                Dispatcher.UIThread.RunJobs();
                var reopenedPage = (DeviceCommunicationPage)window.Content!;
                Assert.AreNotSame(firstPage, reopenedPage);
                Assert.AreSame(viewModel, reopenedPage.DataContext);
                Assert.AreSame(conversation, viewModel.SelectedConversation);
                var list = reopenedPage.FindControl<ItemsControl>("ConversationItemsControl")!;
                Assert.AreSame(conversation.Messages, list.ItemsSource);
                CollectionAssert.AreEqual(new[] { "before navigation", "while away" },
                    conversation.Messages.OfType<DeviceChatMessageItem>().Select(message => message.Text).ToArray());
                Assert.AreSame(file, conversation.Messages[1]);
                Assert.AreEqual(FileTransferStatus.Completed, file.Status);
            }
            finally
            {
                try { window.Close(); }
                finally
                {
                    ConfigManger.Configs = previousConfigs;
                    ServiceManager.Services = previousServices;
                    DeviceCommunicationDiagnostics.Current = previousDiagnostics;
                }
            }
            return true;
        });
    }

    [TestMethod]
    public void SyncDisplayContext_OpensRequestedConversationAfterReturningToChat()
    {
        using var discovery = new FakeDiscoveryService(new DiscoveredDevice { Id = "peer-1", Name = "Phone" },
            new DiscoveredDevice { Id = "peer-2", Name = "Tablet" });
        var messages = new FakeMessageAppService();
        var platform = new FakeChatPlatformService { DisplayContext = new(true, false) };
        using var viewModel = new DeviceCommunicationPageViewModel(discovery, messages,
            new FakeChatAttachmentStore(), platform, new FakeDeviceCommunicationSettings(), new FakeToastService(),
            postToUi: action => action());

        messages.RequestOpenConversation("peer-2");
        viewModel.SyncDisplayContext();
        Assert.AreEqual("peer-1", viewModel.SelectedConversation?.DeviceId);
        Assert.AreEqual("peer-2", messages.GetRequestedConversationId());

        platform.DisplayContext = new(true, true);
        viewModel.SyncDisplayContext();
        Assert.AreEqual("peer-2", viewModel.SelectedConversation?.DeviceId);
        Assert.IsNull(messages.GetRequestedConversationId());
        Assert.AreEqual(IncomingMessageDisplayMode.ShowInCurrentConversation, messages.ResolveIncomingDisplayMode("peer-2"));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task UnreadBadge_PageReloadAndWindowActivation_HideCurrentAndPreserveOther(bool dark)
    {
        await HeadlessTest.RunAsync(() =>
        {
            Application.Current!.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
            var window = new Kitopia.Desktop.Windows.MainWindow
            {
                Width = 1000, Height = 700, WindowState = WindowState.Normal, Content = null
            };
            using var discovery = new FakeDiscoveryService(new DiscoveredDevice { Id = "peer-1", Name = "Phone" },
                new DiscoveredDevice { Id = "peer-2", Name = "Tablet" });
            var platform = new FakeChatPlatformService { DisplayContext = new(false, true) };
            using var viewModel = new DeviceCommunicationPageViewModel(discovery, new FakeMessageAppService(),
                new FakeChatAttachmentStore(), platform, new FakeDeviceCommunicationSettings(), new FakeToastService(),
                postToUi: action => action());
            var first = viewModel.Conversations.Single(value => value.DeviceId == "peer-1");
            var second = viewModel.Conversations.Single(value => value.DeviceId == "peer-2");
            var page = new DeviceCommunicationPage { DataContext = viewModel };
            window.Content = page;
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                window.Show();
                Dispatcher.UIThread.RunJobs();
                typeof(WindowBase).GetMethod("HandleDeactivated", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(window, null);
                first.UnreadCount = 2;
                second.UnreadCount = 103;
                var firstLabel = page.GetVisualDescendants().OfType<TextBlock>()
                    .Single(text => ReferenceEquals(text.DataContext, first) && text.Text == "2");
                Assert.IsTrue(((Border)firstLabel.Parent!).IsVisible);

                // Headless Activate() does not dispatch the platform focus callbacks.
                platform.DisplayContext = new(true, true);
                typeof(WindowBase).GetMethod("HandleActivated", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(window, null);
                Assert.AreEqual(0, first.UnreadCount);
                Assert.IsFalse(((Border)firstLabel.Parent!).IsVisible);
                Assert.AreEqual(103, second.UnreadCount);

                window.Content = null;
                Dispatcher.UIThread.RunJobs();
                first.UnreadCount = 2;
                window.Content = page;
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(0, first.UnreadCount);
                var otherLabel = page.GetVisualDescendants().OfType<TextBlock>()
                    .Single(text => ReferenceEquals(text.DataContext, second) && text.Text == "99+");
                Assert.IsTrue(otherLabel.IsEffectivelyVisible);

                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            }
            finally
            {
                window.Closing += (_, args) => args.Cancel = false;
                window.Close();
            }
        });
    }

    [TestMethod]
    public async Task FilePicker_NotificationOpensAnotherPeer_DoesNotSendSelection()
    {
        var path = Path.GetTempFileName();
        try
        {
            using var discovery = new FakeDiscoveryService(new DiscoveredDevice { Id = "peer-1", Name = "One",
                Ipv4Address = System.Net.IPAddress.Loopback, TcpPort = 53317 });
            discovery.AddDevice(new DiscoveredDevice { Id = "peer-2", Name = "Two",
                Ipv4Address = System.Net.IPAddress.Loopback, TcpPort = 53317 });
            var messages = new FakeMessageAppService();
            var selection = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var chat = new DeviceCommunicationPageViewModel(discovery, messages,
                new FakeChatAttachmentStore { Files = selection.Task }, new FakeChatPlatformService(),
                new FakeDeviceCommunicationSettings(), new FakeToastService(), postToUi: action => action());
            chat.SelectedConversation = chat.Conversations.Single(c => c.DeviceId == "peer-1");
            var send = chat.SendFileCommand.ExecuteAsync(null);
            Assert.IsFalse(send.IsCompleted);
            messages.RequestOpenConversation("peer-2");
            chat.SyncDisplayContext();
            Assert.AreEqual("peer-2", chat.SelectedConversation.DeviceId);
            selection.SetResult([path]);
            await send;
            Assert.IsTrue(chat.Conversations.All(peer => peer.Messages.Count == 0));
            Assert.IsFalse(messages.FileSent.Task.IsCompleted);
        }
        finally { File.Delete(path); }
    }

    [TestMethod]
    public async Task PastedFile_BackgroundFailure_NotifiesOnceAndDoesNotReplaceDraft()
    {
        var path = Path.GetTempFileName();
        try
        {
            using var discovery = new FakeDiscoveryService(new DiscoveredDevice { Id = "peer-1", Name = "One",
                Ipv4Address = System.Net.IPAddress.Loopback, TcpPort = 53317 });
            var notifications = new FakeToastService();
            var messages = new FakeMessageAppService { FileSendException = new TimeoutException() };
            using var chat = new DeviceCommunicationPageViewModel(discovery, messages,
                new FakeChatAttachmentStore(), new FakeChatPlatformService(), new FakeDeviceCommunicationSettings(),
                notifications, new FakeChatClipboardService { LastText = "  pasted  ", Files = [path] }, postToUi: action => action());
            chat.MessageText = "draft";
            await chat.PasteSendCommand.ExecuteAsync(null);
            var notice = await notifications.NotificationShown.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(1, notifications.ShowCount);
            StringAssert.Contains(notice.Text, Path.GetFileName(path));
            StringAssert.Contains(notice.Text, Lang.Get("lang.kitopia.chat_send_timed_out"));
            Assert.AreEqual("draft", chat.MessageText);
            Assert.AreEqual("pasted", ((DeviceChatMessageItem)chat.CurrentMessages[0]).Text);
            Assert.AreEqual(FileTransferStatus.Failed, ((FileChatMessageItem)chat.CurrentMessages[1]).Status);
        }
        finally { File.Delete(path); }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task SendFile_OfferTimeoutAndException_NotifyOnceAndKeepTimeout(bool eventFirst)
    {
        var path = Path.GetTempFileName();
        try
        {
            using var discovery = new FakeDiscoveryService(new DiscoveredDevice { Id = "peer-1", Name = "One",
                Ipv4Address = System.Net.IPAddress.Loopback, TcpPort = 53317 });
            var notifications = new FakeToastService();
            var messages = new FakeMessageAppService { FileSendException = new InvalidOperationException("The peer did not confirm the file offer.") };
            var ui = Channel.CreateUnbounded<Action>();
            using var chat = new DeviceCommunicationPageViewModel(discovery, messages, new FakeChatAttachmentStore(),
                new FakeChatPlatformService(), new FakeDeviceCommunicationSettings(), notifications,
                postToUi: action => ui.Writer.TryWrite(action));
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            chat.SendFiles([path]);
            var card = (FileChatMessageItem)chat.CurrentMessages.Single();
            var failure = await ui.Reader.ReadAsync(deadline.Token);
            await messages.Events.Writer.WriteAsync(FileEvent(card.TrackingTransferId!.Value, FileTransferStatus.Timeout) with
            {
                Direction = FileTransferDirection.Upload, Reason = "offer_not_received", FileName = card.FileName
            }, deadline.Token);
            var timeout = await ui.Reader.ReadAsync(deadline.Token);
            // The receive loop and the sending task post to the UI independently.
            if (eventFirst) timeout();
            failure();
            if (!eventFirst) timeout();
            Assert.AreEqual(FileTransferStatus.Timeout, card.Status);
            Assert.AreEqual(1, notifications.ShowCount);
            StringAssert.Contains((await notifications.NotificationShown.Task.WaitAsync(deadline.Token)).Text, card.FileName);
        }
        finally { File.Delete(path); }
    }

    [TestMethod]
    public void Transfers_SameIdForTwoPeers_ProgressAndDuplicateOffersStayScopedToPeer()
    {
        var id = Guid.NewGuid();
        var offer = FileEvent(id, FileTransferStatus.WaitingForAccept);
        var messages = new FakeMessageAppService(incomingEvents:
        [
            offer, offer with { ConversationId = "peer-2" }, FileEvent(id, FileTransferStatus.InProgress),
            FileEvent(id, FileTransferStatus.Completed) with { ConversationId = "peer-2" },
            offer with { ConversationId = "peer-2" }
        ]);
        using var discovery = new FakeDiscoveryService(new DiscoveredDevice { Id = "peer-1", Name = "One" });
        using var chat = new DeviceCommunicationPageViewModel(discovery, messages, new FakeChatAttachmentStore(),
            new FakeChatPlatformService(), new FakeDeviceCommunicationSettings(), new FakeToastService(), postToUi: action => action());
        var first = (FileChatMessageItem)chat.Conversations.Single(c => c.DeviceId == "peer-1").Messages.Single();
        var second = (FileChatMessageItem)chat.Conversations.Single(c => c.DeviceId == "peer-2").Messages.Single();
        Assert.AreEqual(0.5, first.ReceiveProgress);
        Assert.AreEqual(FileTransferStatus.Completed, second.Status);
    }

    [TestMethod]
    public async Task SendFiles_DroppedLocalFile_SendsToSelectedConversation()
    {
        var filePath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.txt");
        var expectedContent = "dragged file content";
        await File.WriteAllTextAsync(filePath, expectedContent);

        try
        {
            var messageService = new FakeMessageAppService();
            var store = new FakeChatAttachmentStore();
            using var viewModel = new DeviceCommunicationPageViewModel(
                new FakeDiscoveryService(new DiscoveredDevice { Id = "peer-1", Name = "Phone", Ipv4Address = System.Net.IPAddress.Loopback, TcpPort = 53317 }),
                messageService,
                store,
                new FakeChatPlatformService(),
                new FakeDeviceCommunicationSettings(),
                new FakeToastService(),
                postToUi: action => action());
            viewModel.SelectedConversation = viewModel.Conversations.Single();

            viewModel.SendFiles([filePath]);

            var sentFile = await messageService.FileSent.Task.WaitAsync(TimeSpan.FromSeconds(2));
            var bubble = (FileChatMessageItem)viewModel.SelectedConversation.Messages.Single();
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            System.ComponentModel.PropertyChangedEventHandler handler = (_, _) =>
            {
                if (!bubble.IsTransferActive) completed.TrySetResult();
            };
            bubble.PropertyChanged += handler;
            try
            {
                if (bubble.IsTransferActive)
                    await completed.Task.WaitAsync(TimeSpan.FromSeconds(2));
            }
            finally
            {
                bubble.PropertyChanged -= handler;
            }
            Assert.AreEqual(FileTransferStatus.Completed, bubble.Status);
            Assert.AreEqual("peer-1", sentFile.DeviceId);
            Assert.AreEqual(Path.GetFileName(filePath), sentFile.Message.FileName);
            Assert.AreEqual(expectedContent, System.Text.Encoding.UTF8.GetString(sentFile.Content));
            Assert.AreEqual(1, store.IconRequests);
        }
        finally
        {
            File.Delete(filePath);
        }
    }

    [TestMethod]
    public void SendFiles_BluetoothOnlyPeer_DisablesAttachmentsAndDoesNotSend()
    {
        var messages = new FakeMessageAppService();
        using var discovery = new FakeDiscoveryService(new DiscoveredDevice { Id = "peer", Name = "BLE phone", HasBluetooth = true });
        using var viewModel = new DeviceCommunicationPageViewModel(discovery, messages,
            new FakeChatAttachmentStore(), new FakeChatPlatformService(), new FakeDeviceCommunicationSettings(),
            new FakeToastService(), postToUi: action => action());
        viewModel.SelectedConversation = viewModel.Conversations.Single();
        Assert.IsFalse(viewModel.CanSendFiles);
        Assert.IsFalse(viewModel.SendFileCommand.CanExecute(null));
        viewModel.SendFiles(["not-sent.txt"]);
        Assert.IsFalse(messages.FileSent.Task.IsCompleted);
        StringAssert.Contains(viewModel.SelectedConversation.AddressSummaryText, Lang.Get("lang.kitopia.bluetooth_text_only"));
    }

    [TestMethod]
    public void SelectedBluetoothPeer_WlanChanges_RefreshAttachmentAvailability()
    {
        var peer = new DiscoveredDevice { Id = "peer", HasBluetooth = true };
        using var discovery = new FakeDiscoveryService(peer);
        using var viewModel = new DeviceCommunicationPageViewModel(discovery, new FakeMessageAppService(),
            new FakeChatAttachmentStore(), new FakeChatPlatformService(), new FakeDeviceCommunicationSettings(),
            new FakeToastService(), postToUi: action => action());
        viewModel.SelectedConversation = viewModel.Conversations.Single();
        var notifications = 0;
        viewModel.SendFileCommand.CanExecuteChanged += (_, _) => notifications++;
        Assert.IsFalse(viewModel.CanSendFiles);
        peer.Ipv4Address = System.Net.IPAddress.Loopback;
        peer.TcpPort = 53317;
        Assert.IsTrue(viewModel.CanSendFiles);
        Assert.IsTrue(viewModel.SendFileCommand.CanExecute(null));
        Assert.IsTrue(notifications > 0);
        var added = notifications;
        peer.Ipv4Address = System.Net.IPAddress.None;
        Assert.IsFalse(viewModel.CanSendFiles);
        Assert.IsFalse(viewModel.SendFileCommand.CanExecute(null));
        Assert.IsTrue(notifications > added);
    }

    [TestMethod]
    public async Task IncomingFile_RejectCommand_ShowsRejectedAndDisablesReceiveActions()
    {
        using var discovery = new FakeDiscoveryService(new DiscoveredDevice { Id = "peer-1", Name = "Phone" });
        var offer = FileEvent(Guid.NewGuid(), FileTransferStatus.WaitingForAccept);
        using var viewModel = new DeviceCommunicationPageViewModel(discovery, new FakeMessageAppService(offer),
            new FakeChatAttachmentStore(), new FakeChatPlatformService(), new FakeDeviceCommunicationSettings(),
            new FakeToastService(), postToUi: action => action());
        var item = viewModel.Conversations.Single().Messages.OfType<FileChatMessageItem>().Single();

        await viewModel.RejectIncomingOfferCommand.ExecuteAsync(item);

        Assert.AreEqual(FileTransferStatus.Rejected, item.Status);
        Assert.AreEqual(Lang.Get("lang.kitopia.rejected"), item.StateText);
        Assert.IsFalse(item.CanHandleIncomingOffer);
        Assert.IsFalse(item.IsTransferActive);
        Assert.IsFalse(item.CanUseLocalFile);
        StringAssert.Contains(viewModel.Conversations.Single().LastMessagePreview, item.StateText);
    }

    [TestMethod]
    [DataRow(FileTransferStatus.Rejected, "lang.kitopia.rejected")]
    [DataRow(FileTransferStatus.Cancelled, "lang.kitopia.cancelled")]
    [DataRow(FileTransferStatus.Timeout, "lang.kitopia.transfer_timed_out")]
    [DataRow(FileTransferStatus.Failed, "lang.kitopia.failed")]
    public void IncomingFile_TerminalEventThenLateProgress_PreservesTerminalState(FileTransferStatus status, string key)
    {
        using var discovery = new FakeDiscoveryService(new DiscoveredDevice { Id = "peer-1", Name = "Phone" });
        var transferId = Guid.NewGuid();
        var events = new[]
        {
            FileEvent(transferId, FileTransferStatus.WaitingForAccept),
            FileEvent(transferId, FileTransferStatus.InProgress),
            FileEvent(transferId, status),
            FileEvent(transferId, FileTransferStatus.Accepted),
            FileEvent(transferId, FileTransferStatus.InProgress),
            FileEvent(transferId, FileTransferStatus.Completed)
        };
        using var viewModel = new DeviceCommunicationPageViewModel(discovery, new FakeMessageAppService(incomingEvents: events),
            new FakeChatAttachmentStore(), new FakeChatPlatformService(), new FakeDeviceCommunicationSettings(),
            new FakeToastService(), postToUi: action => action());
        var item = viewModel.Conversations.Single().Messages.OfType<FileChatMessageItem>().Single();

        Assert.AreEqual(status, item.Status);
        Assert.AreEqual(Lang.Get(key), item.StateText);
        Assert.IsFalse(item.IsReceiving);
        Assert.IsFalse(item.CanHandleIncomingOffer);
        Assert.IsFalse(item.IsTransferActive);
        Assert.IsFalse(item.CanUseLocalFile);
        Assert.AreEqual(0d, item.TransferSpeedBytesPerSecond);
        var lastPreview = viewModel.Conversations.Single().LastMessagePreview;
        Assert.IsFalse(string.IsNullOrWhiteSpace(lastPreview));
        StringAssert.Contains(lastPreview, item.FileName);
    }

    [TestMethod]
    public void IncomingFile_CompletedBeforeLateAcceptance_KeepsSavedPathAndOneCard()
    {
        using var discovery = new FakeDiscoveryService(new DiscoveredDevice { Id = "peer-1", Name = "Phone" });
        var transferId = Guid.NewGuid();
        var path = Path.GetTempFileName();
        try
        {
            var events = new[]
            {
                FileEvent(transferId, FileTransferStatus.WaitingForAccept),
                FileEvent(transferId, FileTransferStatus.InProgress),
                FileEvent(transferId, FileTransferStatus.Completed) with { LocalFilePath = path },
                FileEvent(transferId, FileTransferStatus.Accepted),
                FileEvent(transferId, FileTransferStatus.Delivered),
                FileEvent(transferId, FileTransferStatus.InProgress),
                FileEvent(transferId, FileTransferStatus.WaitingForAccept)
            };
            using var viewModel = new DeviceCommunicationPageViewModel(discovery, new FakeMessageAppService(incomingEvents: events),
                new FakeChatAttachmentStore(), new FakeChatPlatformService(), new FakeDeviceCommunicationSettings(),
                new FakeToastService(), postToUi: action => action());
            var item = viewModel.Conversations.Single().Messages.OfType<FileChatMessageItem>().Single();
            Assert.AreEqual(FileTransferStatus.Completed, item.Status);
            Assert.AreEqual(Lang.Get("lang.kitopia.saved"), item.StateText);
            Assert.AreEqual(path, item.LocalFilePath);
            Assert.AreEqual(1d, item.ReceiveProgress);
            Assert.IsTrue(item.CanUseLocalFile);
            Assert.IsFalse(item.IsReceiving);
            Assert.IsFalse(item.CanHandleIncomingOffer);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public void IncomingFile_ProgressWithoutLocalAccept_UpdatesCardAndHidesOfferActions()
    {
        using var discovery = new FakeDiscoveryService(new DiscoveredDevice { Id = "peer-1", Name = "Phone" });
        var transferId = Guid.NewGuid();
        using var viewModel = new DeviceCommunicationPageViewModel(discovery,
            new FakeMessageAppService(incomingEvents: new[]
            {
                FileEvent(transferId, FileTransferStatus.WaitingForAccept),
                FileEvent(transferId, FileTransferStatus.InProgress),
                FileEvent(transferId, FileTransferStatus.Accepted)
            }), new FakeChatAttachmentStore(), new FakeChatPlatformService(), new FakeDeviceCommunicationSettings(),
            new FakeToastService(), postToUi: action => action());
        var item = viewModel.Conversations.Single().Messages.OfType<FileChatMessageItem>().Single();
        Assert.AreEqual(FileTransferStatus.InProgress, item.Status);
        StringAssert.Contains(item.StateText, "50%");
        Assert.IsTrue(item.IsReceiving);
        Assert.IsTrue(item.IsTransferActive);
        Assert.IsFalse(item.CanHandleIncomingOffer);
    }

    [TestMethod]
    public async Task IncomingFile_StreamTarget_PreservesDisplayPathAndWriter()
    {
        var transferId = Guid.NewGuid();
        var target = new ChatFileSaveTarget("content://documents/file", null, _ => ValueTask.FromResult<Stream>(new MemoryStream()));
        using var discovery = new FakeDiscoveryService(new DiscoveredDevice { Id = "peer-1", Name = "Phone",
            Ipv4Address = System.Net.IPAddress.Loopback, TcpPort = 53317 });
        var messages = new FakeMessageAppService(FileEvent(transferId, FileTransferStatus.WaitingForAccept));
        using var viewModel = new DeviceCommunicationPageViewModel(discovery, messages,
            new FakeChatAttachmentStore { SaveTarget = target }, new FakeChatPlatformService(),
            new FakeDeviceCommunicationSettings(), new FakeToastService(), postToUi: action => action());
        var item = viewModel.CurrentMessages.OfType<FileChatMessageItem>().Single();

        await viewModel.AcceptIncomingOfferCommand.ExecuteAsync(item);

        Assert.AreEqual(("peer-1", transferId, target.DisplayPath), messages.AcceptedTransfer);
        Assert.AreSame(target.OpenWriteAsync, messages.AcceptedWriter);
        Assert.IsNull(item.LocalFilePath);
        Assert.AreEqual(FileTransferStatus.Accepted, item.Status);
    }

    [TestMethod]
    public async Task IncomingFile_CompletesWhileAcceptCallIsPending_PreservesSavedStateAndPreview()
    {
        var transferId = Guid.NewGuid();
        var path = Path.GetTempFileName();
        var acceptReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var discovery = new FakeDiscoveryService(new DiscoveredDevice { Id = "peer-1", Name = "Phone",
            Ipv4Address = System.Net.IPAddress.Loopback, TcpPort = 53317 });
        var messages = new FakeMessageAppService(FileEvent(transferId, FileTransferStatus.WaitingForAccept))
        {
            AcceptAction = () => new ValueTask(acceptReturned.Task)
        };
        using var viewModel = new DeviceCommunicationPageViewModel(discovery, messages,
            new FakeChatAttachmentStore { SaveTarget = ChatFileSaveTarget.FromLocalPath(path) },
            new FakeChatPlatformService(), new FakeDeviceCommunicationSettings(), new FakeToastService(),
            postToUi: action => action());
        var conversation = viewModel.Conversations.Single();
        var item = conversation.Messages.OfType<FileChatMessageItem>().Single();
        item.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(item.Status) && item.Status == FileTransferStatus.Completed)
                completed.TrySetResult();
        };
        try
        {
            var accept = viewModel.AcceptIncomingOfferCommand.ExecuteAsync(item);
            Assert.IsFalse(accept.IsCompleted);
            Assert.AreEqual(("peer-1", transferId, path), messages.AcceptedTransfer);
            Assert.IsNull(messages.AcceptedWriter, "Local targets must use the file-path overload.");
            Assert.AreEqual(FileTransferStatus.Accepted, item.Status);
            Assert.IsTrue(messages.Events.Writer.TryWrite(FileEvent(transferId, FileTransferStatus.Completed) with { LocalFilePath = path }));
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(2));
            acceptReturned.SetResult();
            await accept;

            Assert.AreEqual(FileTransferStatus.Completed, item.Status);
            Assert.AreEqual(1d, item.ReceiveProgress);
            Assert.IsTrue(item.CanUseLocalFile);
            StringAssert.Contains(conversation.LastMessagePreview, Lang.Get("lang.kitopia.saved"));
        }
        finally
        {
            acceptReturned.TrySetResult();
            File.Delete(path);
        }
    }

    [TestMethod]
    public async Task CancelTransfer_AfterSelectingAnotherConversation_CancelsCardConversation()
    {
        using var discovery = new FakeDiscoveryService(new DiscoveredDevice { Id = "peer-1", Name = "Phone" },
            new DiscoveredDevice { Id = "peer-2", Name = "Tablet" });
        var messages = new FakeMessageAppService(FileEvent(Guid.NewGuid(), FileTransferStatus.WaitingForAccept));
        using var viewModel = new DeviceCommunicationPageViewModel(discovery, messages,
            new FakeChatAttachmentStore(), new FakeChatPlatformService(), new FakeDeviceCommunicationSettings(),
            new FakeToastService(), postToUi: action => action());
        var conversation = viewModel.Conversations.Single(value => value.DeviceId == "peer-1");
        var item = conversation.Messages.OfType<FileChatMessageItem>().Single();
        viewModel.SelectedConversation = viewModel.Conversations.Single(value => value.DeviceId == "peer-2");

        await viewModel.CancelTransferCommand.ExecuteAsync(item);

        Assert.AreEqual(("peer-1", item.TrackingTransferId!.Value), messages.CancelledTransfer);
        Assert.AreEqual(FileTransferStatus.Cancelled, item.Status);
        StringAssert.Contains(conversation.LastMessagePreview, item.StateText);
    }

    [TestMethod]
    public async Task TextMessage_ContextMenuCopy_CopiesSelectionOrFullMessage()
    {
        await HeadlessTest.RunAsync(async () =>
        {
            using var discovery = new FakeDiscoveryService(new DiscoveredDevice { Id = "peer-1", Name = "Phone" });
            using var viewModel = new DeviceCommunicationPageViewModel(discovery, new FakeMessageAppService(),
                new FakeChatAttachmentStore(), new FakeChatPlatformService(), new FakeDeviceCommunicationSettings(),
                new FakeToastService(), postToUi: action => action());
            var conversation = viewModel.Conversations.Single();
            const string incomingText = "Line 1\nLine 2\nLine 3";
            const string outgoingText = "Win 1\r\nWin 2\r\nWin 3";
            conversation.Messages.Add(new DeviceChatMessageItem(incomingText, isOutgoing: false, DateTimeOffset.Now));
            conversation.Messages.Add(new DeviceChatMessageItem(outgoingText, isOutgoing: true, DateTimeOffset.Now));
            var page = new DeviceCommunicationPage { DataContext = viewModel };
            var window = new Window { Width = 800, Height = 600, Content = page };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var list = page.FindControl<ItemsControl>("ConversationItemsControl")!;
                var textBlocks = list.GetVisualDescendants().OfType<SelectableTextBlock>().ToList();
                Assert.HasCount(2, textBlocks, "Each realized message must build only one text control.");
                Assert.HasCount(2, list.GetVisualDescendants().OfType<ChatMessageImage>().ToList());
                var incomingTextBlock = textBlocks.Single(v => v.Text == incomingText && v.IsEffectivelyVisible);
                var outgoingTextBlock = textBlocks.Single(v => v.Text == outgoingText && v.IsEffectivelyVisible);
                Assert.AreEqual(Avalonia.Layout.HorizontalAlignment.Left,
                    incomingTextBlock.GetVisualAncestors().OfType<Border>().First().HorizontalAlignment);
                Assert.AreEqual(Avalonia.Layout.HorizontalAlignment.Right,
                    outgoingTextBlock.GetVisualAncestors().OfType<Border>().First().HorizontalAlignment);

                // 1. Nothing selected + right-click opens single enabled "复制" menu item and copies full message.
                var pt1 = incomingTextBlock.TranslatePoint(new Point(5, 5), window)!.Value;
                window.MouseDown(pt1, MouseButton.Right);
                window.MouseUp(pt1, MouseButton.Right);
                Dispatcher.UIThread.RunJobs();

                var incomingFlyout = incomingTextBlock.ContextFlyout as MenuFlyout;
                Assert.IsNotNull(incomingFlyout);
                Assert.IsTrue(incomingFlyout.IsOpen);
                var copyItem1 = incomingFlyout.Items.OfType<MenuItem>().Single();
                Assert.AreEqual(Lang.Get("lang.kitopia.copy"), copyItem1.Header);
                Assert.IsTrue(copyItem1.IsEnabled);

                var itemPt1 = copyItem1.TranslatePoint(new Point(10, 10), TopLevel.GetTopLevel(copyItem1)!)!.Value;
                window.MouseDown(itemPt1, MouseButton.Left);
                window.MouseUp(itemPt1, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(incomingText, await Avalonia.Input.Platform.ClipboardExtensions.TryGetTextAsync(window.Clipboard!));

                // 2. Right-click on the bubble padding around an outgoing text message also copies full message.
                await window.Clipboard!.ClearAsync();
                var outgoingBubble = outgoingTextBlock.GetVisualAncestors().OfType<Border>().First();
                var paddingPt = outgoingBubble.TranslatePoint(new Point(4, 4), window)!.Value;
                window.MouseDown(paddingPt, MouseButton.Right);
                window.MouseUp(paddingPt, MouseButton.Right);
                Dispatcher.UIThread.RunJobs();

                var outgoingFlyout = outgoingTextBlock.ContextFlyout as MenuFlyout;
                Assert.IsNotNull(outgoingFlyout);
                Assert.IsTrue(outgoingFlyout.IsOpen);
                var copyItem2 = outgoingFlyout.Items.OfType<MenuItem>().Single();
                Assert.IsTrue(copyItem2.IsEnabled);
                var itemPt2 = copyItem2.TranslatePoint(new Point(10, 10), TopLevel.GetTopLevel(copyItem2)!)!.Value;
                window.MouseDown(itemPt2, MouseButton.Left);
                window.MouseUp(itemPt2, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(outgoingText, await Avalonia.Input.Platform.ClipboardExtensions.TryGetTextAsync(window.Clipboard!));

                // 3. Mouse drag-selection across line breaks + right-click inside selection copies only selected text.
                await window.Clipboard!.ClearAsync();
                var dragStart = outgoingTextBlock.TranslatePoint(new Point(2, 5), window)!.Value;
                var dragEnd = outgoingTextBlock.TranslatePoint(
                    new Point(Math.Max(20, outgoingTextBlock.Bounds.Width - 2), Math.Max(10, outgoingTextBlock.Bounds.Height - 5)),
                    window)!.Value;
                window.MouseDown(dragStart, MouseButton.Left);
                window.MouseMove(dragEnd, RawInputModifiers.LeftMouseButton);
                window.MouseUp(dragEnd, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(outgoingText, outgoingTextBlock.SelectedText);

                outgoingTextBlock.SelectionStart = 4;
                outgoingTextBlock.SelectionEnd = 12;
                Dispatcher.UIThread.RunJobs();
                var expectedPartial = outgoingTextBlock.SelectedText;
                Assert.AreEqual("1\r\nWin 2", expectedPartial);

                var midPt = outgoingTextBlock.TranslatePoint(new Point(10, outgoingTextBlock.Bounds.Height / 2), window)!.Value;
                window.MouseDown(midPt, MouseButton.Right);
                window.MouseUp(midPt, MouseButton.Right);
                Dispatcher.UIThread.RunJobs();

                Assert.IsTrue(outgoingFlyout.IsOpen);
                var itemPt3 = copyItem2.TranslatePoint(new Point(10, 10), TopLevel.GetTopLevel(copyItem2)!)!.Value;
                window.MouseDown(itemPt3, MouseButton.Left);
                window.MouseUp(itemPt3, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(expectedPartial, await Avalonia.Input.Platform.ClipboardExtensions.TryGetTextAsync(window.Clipboard!));

                // 4. Image-only bubble does not open the text copy flyout on bubble padding.
                using var source = new OpenCvSharp.Mat(32, 32, OpenCvSharp.MatType.CV_8UC3, OpenCvSharp.Scalar.Black);
                OpenCvSharp.Cv2.ImEncode(".png", source, out var imageBytes);
                var imageMessage = DeviceChatMessageItem.CreateImage(imageBytes, isOutgoing: false, DateTimeOffset.Now);
                conversation.Messages.Add(imageMessage);
                Dispatcher.UIThread.RunJobs();
                var imageControl = page.GetVisualDescendants().OfType<Image>()
                    .Single(value => value.IsEffectivelyVisible && ReferenceEquals(value.DataContext, imageMessage));
                var imageBubble = imageControl.GetVisualAncestors().OfType<Border>().First();
                var imagePaddingPt = imageBubble.TranslatePoint(new Point(2, 2), window)!.Value;
                window.MouseDown(imagePaddingPt, MouseButton.Right);
                window.MouseUp(imagePaddingPt, MouseButton.Right);
                Dispatcher.UIThread.RunJobs();
                Assert.IsFalse(((MenuFlyout)imageControl.ContextFlyout!).IsOpen);

                return true;
            }
            finally
            {
                window.Close();
            }
        });
    }

    [TestMethod]
    public async Task TextMessage_WithClipboardService_RoutesContextCopyAndCtrlC()
    {
        await HeadlessTest.RunAsync(async () =>
        {
            var clipboard = new FakeChatClipboardService();
            using var discovery = new FakeDiscoveryService(new DiscoveredDevice { Id = "peer-1", Name = "Phone" });
            using var viewModel = new DeviceCommunicationPageViewModel(discovery, new FakeMessageAppService(),
                new FakeChatAttachmentStore(), new FakeChatPlatformService(), new FakeDeviceCommunicationSettings(),
                new FakeToastService(), clipboard, postToUi: action => action());
            const string text = "First\r\nSecond";
            viewModel.Conversations.Single().Messages.Add(new DeviceChatMessageItem(text, isOutgoing: false, DateTimeOffset.Now));
            var page = new DeviceCommunicationPage { DataContext = viewModel };
            var window = new Window { Width = 800, Height = 600, Content = page };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var textBlock = page.GetVisualDescendants().OfType<SelectableTextBlock>()
                    .Single(value => value.IsEffectivelyVisible && value.Text == text);

                // Unselected context menu copy uses IChatClipboardService.
                var flyout = (MenuFlyout)textBlock.ContextFlyout!;
                flyout.ShowAt(textBlock);
                Dispatcher.UIThread.RunJobs();
                var copyItem = flyout.Items.OfType<MenuItem>().Single();
                Assert.IsTrue(copyItem.IsEnabled);
                copyItem.Command!.Execute(copyItem.CommandParameter);
                Dispatcher.UIThread.RunJobs();
                flyout.Hide();
                Assert.AreEqual(text, clipboard.LastText);

                // Selected Ctrl+C also routes through IChatClipboardService.
                clipboard.LastText = null;
                textBlock.Focus();
                textBlock.SelectionStart = 0;
                textBlock.SelectionEnd = 5;
                Dispatcher.UIThread.RunJobs();
                window.KeyPress(Key.C, RawInputModifiers.Control, PhysicalKey.C, "c");
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual("First", clipboard.LastText);

                return true;
            }
            finally
            {
                window.Close();
            }
        });
    }

    [TestMethod]
    [DataRow(280, "zh-CN", false)]
    [DataRow(360, "en-US", true)]
    [DataRow(1200, "zh-CN", false)]
    public async Task ChatPage_LongTextAndPortraitImage_FitViewportAndPreviewWorks(int width, string language, bool dark)
    {
        await HeadlessTest.RunAsync(() =>
        {
            var originalLanguage = Lang.Current.Language;
            Lang.Current.UseLanguage(language);
            Application.Current!.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
            using var discovery = new FakeDiscoveryService(new DiscoveredDevice
            {
                Id = "peer-1", Name = "Desktop-with-a-very-long-computer-name", CustomName = "Long device name for layout verification",
                OperatingSystem = "Windows", Ipv4Address = System.Net.IPAddress.Parse("192.168.1.100"),
                Ipv6Address = System.Net.IPAddress.Parse("2001:db8:1234:5678:9012:abcd:ef01:2345")
            });
            using var viewModel = new DeviceCommunicationPageViewModel(discovery, new FakeMessageAppService(),
                new FakeChatAttachmentStore(), new FakeChatPlatformService(), new FakeDeviceCommunicationSettings(),
                new FakeToastService(), postToUi: action => action());
            var conversation = viewModel.Conversations.Single();
            var text = string.Concat(Enumerable.Repeat("Long-text-without-spaces-", 8));
            conversation.Messages.Add(new DeviceChatMessageItem(text, false, DateTimeOffset.Now));
            conversation.Messages.Add(new DeviceChatMessageItem(text, true, DateTimeOffset.Now) { IsFailed = true });
            using var source = new OpenCvSharp.Mat(800, 160, OpenCvSharp.MatType.CV_8UC3, new OpenCvSharp.Scalar(64, 164, 72));
            OpenCvSharp.Cv2.ImEncode(".png", source, out var imageBytes);
            var image = DeviceChatMessageItem.CreateImage(imageBytes, false, DateTimeOffset.Now);
            conversation.Messages.Add(image);
            var page = new DeviceCommunicationPage { DataContext = viewModel };
            var window = new Window { Width = width, Height = 900, Content = page };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                var list = page.FindControl<ItemsControl>("ConversationItemsControl")!;
                foreach (var control in list.GetVisualDescendants().OfType<Control>()
                             .Where(value => value.IsEffectivelyVisible && value is TextBlock or SelectableTextBlock or Image))
                {
                    var position = control.TranslatePoint(default, list)!.Value;
                    Assert.IsTrue(position.X >= -0.5 && position.X + control.Bounds.Width <= list.Bounds.Width + 0.5,
                        $"{control.GetType().Name} exceeds message viewport at {width}.");
                }
                var thumbnail = list.GetVisualDescendants().OfType<ChatMessageImage>().Single(value => value.IsEffectivelyVisible);
                Assert.IsTrue(thumbnail.Bounds.Height <= 320);
                var small = (Bitmap)thumbnail.Source!;
                Assert.IsTrue(small.PixelSize.Height is > 0 and <= 640);
                Assert.IsTrue(small.PixelSize.Width < small.PixelSize.Height);
                Assert.AreSame(imageBytes, image.ImageBytes);
                var point = thumbnail.TranslatePoint(new Point(thumbnail.Bounds.Width / 2, thumbnail.Bounds.Height / 2), window)!.Value;
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                var overlay = page.FindControl<Border>("ImagePreviewOverlay")!;
                Assert.IsTrue(overlay.IsVisible);
                var preview = page.FindControl<Image>("ImagePreviewContent")!;
                var full = (Bitmap)preview.Source!;
                Assert.AreNotSame(small, full);
                Assert.AreEqual(new PixelSize(160, 800), full.PixelSize);
                var title = page.FindControl<TextBlock>("ImagePreviewTitle")!;
                var toolbar = overlay.GetVisualDescendants().OfType<StackPanel>().Single();
                Assert.IsTrue(title.Bounds.Width <= overlay.Bounds.Width);
                Assert.IsTrue(toolbar.Bounds.Width <= overlay.Bounds.Width - overlay.Padding.Left - overlay.Padding.Right);
                Assert.IsTrue(title.TranslatePoint(default, overlay)!.Value.Y + title.Bounds.Height <= toolbar.TranslatePoint(default, overlay)!.Value.Y);
                overlay.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
                Assert.IsFalse(overlay.IsVisible);
                Assert.IsNull(preview.Source);
                Assert.AreSame(small, thumbnail.Source);

                using (var touch = window.TouchBegin(point, RawInputModifiers.None))
                {
                    Assert.IsFalse(overlay.IsVisible, "Touching a thumbnail must not intercept a possible scroll.");
                    var dragged = new Point(point.X, point.Y - 48);
                    window.TouchMove(touch, dragged, RawInputModifiers.None);
                    window.TouchEnd(touch, dragged, RawInputModifiers.None);
                }
                Dispatcher.UIThread.RunJobs();
                Assert.IsFalse(overlay.IsVisible, "Dragging across a thumbnail must not open the preview.");
                Assert.IsNull(preview.Source);

                var flyout = (MenuFlyout)thumbnail.ContextFlyout!;
                flyout.ShowAt(thumbnail);
                Dispatcher.UIThread.RunJobs();
                var enlarge = flyout.Items.OfType<MenuItem>().Single(value => Equals(value.Header, Lang.Get("lang.kitopia.enlarge")));
                Assert.IsNotNull(enlarge.Command);
                enlarge.Command.Execute(enlarge.CommandParameter);
                flyout.Hide();
                Assert.IsTrue(overlay.IsVisible);
                Assert.AreNotSame(full, preview.Source);
                Assert.AreEqual(new PixelSize(160, 800), ((Bitmap)preview.Source!).PixelSize);
                viewModel.SelectedConversation = null;
                Assert.IsFalse(overlay.IsVisible);
                Assert.IsNull(preview.Source);
                Dispatcher.UIThread.RunJobs();
                Assert.IsNull(thumbnail.Source);
                Assert.AreSame(image, conversation.Messages.Last());
                foreach (var label in page.GetVisualDescendants().OfType<TextBlock>().Where(value => value.IsEffectivelyVisible))
                {
                    var position = label.TranslatePoint(default, page)!.Value;
                    Assert.IsTrue(position.X >= -0.5 && position.X + label.Bounds.Width <= page.Bounds.Width + 0.5,
                        $"{label.Text} exceeds conversation list at {width}.");
                }
            }
            finally
            {
                window.Close();
                Lang.Current.UseLanguage(originalLanguage);
            }
        });
    }

    [TestMethod]
    public async Task ChatImages_SharedHistory_EachPageOwnsItsBitmapsAndCopiesOriginalBytes()
    {
        await HeadlessTest.RunAsync(() =>
        {
            using var source = new OpenCvSharp.Mat(320, 1280, OpenCvSharp.MatType.CV_8UC3, OpenCvSharp.Scalar.Black);
            OpenCvSharp.Cv2.ImEncode(".png", source, out var bytes);
            using var discovery = new FakeDiscoveryService(new DiscoveredDevice { Id = "peer-1", Name = "Phone" });
            var clipboard = new FakeChatClipboardService();
            var messages = new FakeMessageAppService(new ChatMessageReceivedEvent(
                new ImageChatMessage("peer-1", Guid.NewGuid(), bytes.Length, "image/png", true),
                bytes, "peer-1", DateTimeOffset.UtcNow));
            using var viewModel = new DeviceCommunicationPageViewModel(discovery, messages,
                new FakeChatAttachmentStore(), new FakeChatPlatformService(), new FakeDeviceCommunicationSettings(),
                new FakeToastService(), clipboard, postToUi: action => action());
            var image = (DeviceChatMessageItem)viewModel.Conversations.Single().Messages.Single();
            Assert.AreSame(bytes, image.ImageBytes);
            var first = new DeviceCommunicationPage { DataContext = viewModel, Width = 460 };
            var second = new DeviceCommunicationPage { DataContext = viewModel, Width = 460 };
            var host = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Children = { first, second } };
            var window = new Window { Width = 920, Height = 600, Content = host };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var firstRow = first.GetVisualDescendants().OfType<ChatMessageImage>().Single(x => x.IsEffectivelyVisible);
                var secondRow = second.GetVisualDescendants().OfType<ChatMessageImage>().Single(x => x.IsEffectivelyVisible);
                var secondSmall = (Bitmap)secondRow.Source!;
                Assert.IsTrue(secondSmall.PixelSize.Width is > 0 and <= 640);
                Assert.IsNotNull(firstRow.Source);
                Assert.AreNotSame(firstRow.Source, secondSmall);
                Assert.IsTrue(first.GetVisualDescendants().OfType<ChatMessageImage>()
                    .Where(x => !x.IsEffectivelyVisible).All(x => x.Source is null));
                var firstPreview = first.FindControl<Image>("ImagePreviewContent")!;
                var secondPreview = second.FindControl<Image>("ImagePreviewContent")!;
                var flyout = (MenuFlyout)firstRow.ContextFlyout!;
                flyout.ShowAt(firstRow);
                Dispatcher.UIThread.RunJobs();
                var copy = flyout.Items.OfType<MenuItem>().Single(x => Equals(x.Header, Lang.Get("lang.kitopia.copy_image")));
                copy.Command!.Execute(copy.CommandParameter);
                Assert.IsTrue(clipboard.LastImage.Span.SequenceEqual(bytes));
                var enlarge = flyout.Items.OfType<MenuItem>().Single(x => Equals(x.Header, Lang.Get("lang.kitopia.enlarge")));
                enlarge.Command!.Execute(enlarge.CommandParameter);
                flyout.Hide();
                Assert.AreEqual(new PixelSize(1280, 320), ((Bitmap)firstPreview.Source!).PixelSize);
                Assert.IsNull(secondPreview.Source);
                second.PreviewImageCommand.Execute(image);
                var secondFull = (Bitmap)secondPreview.Source!;
                Assert.AreNotSame(firstPreview.Source, secondFull);

                first.IsVisible = false;
                Assert.IsNull(firstPreview.Source);
                Assert.IsNull(firstRow.Source);
                first.IsVisible = true;
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(new PixelSize(1280, 320), ((Bitmap)firstPreview.Source!).PixelSize);
                host.Children.Remove(first);
                Dispatcher.UIThread.RunJobs();
                Assert.IsNull(firstPreview.Source);
                Assert.IsNull(firstRow.Source);
                Assert.AreSame(secondSmall, secondRow.Source);
                Assert.AreSame(secondFull, secondPreview.Source);
                Assert.AreEqual(new PixelSize(1280, 320), secondFull.PixelSize);
                Assert.AreSame(image, viewModel.Conversations.Single().Messages.Single());
            }
            finally
            {
                window.Close();
            }
        });
    }

    [TestMethod]
    public async Task ChatImages_LongHistory_VirtualizesBothDirectionsAndReleasesOffscreenImages()
    {
        await HeadlessTest.RunAsync(() =>
        {
            using var source = new OpenCvSharp.Mat(128, 256, OpenCvSharp.MatType.CV_8UC3, OpenCvSharp.Scalar.Black);
            OpenCvSharp.Cv2.ImEncode(".png", source, out var bytes);
            using var discovery = new FakeDiscoveryService(new DiscoveredDevice { Id = "peer-1", Name = "Phone" });
            using var viewModel = new DeviceCommunicationPageViewModel(discovery, new FakeMessageAppService(),
                new FakeChatAttachmentStore(), new FakeChatPlatformService(), new FakeDeviceCommunicationSettings(),
                new FakeToastService(), postToUi: action => action());
            var history = viewModel.Conversations.Single().Messages;
            for (var i = 0; i < 80; i++)
                history.Add(DeviceChatMessageItem.CreateImage(bytes, i % 2 == 1, DateTimeOffset.Now));
            var page = new DeviceCommunicationPage { DataContext = viewModel };
            var window = new Window { Width = 800, Height = 600, Content = page };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var list = page.FindControl<ItemsControl>("ConversationItemsControl")!;
                Assert.IsTrue(list.GetRealizedContainers().Count() < history.Count);
                var last = list.GetVisualDescendants().OfType<ChatMessageImage>()
                    .Single(x => ReferenceEquals(x.DataContext, history.Last()) && x.IsEffectivelyVisible);
                var lastBitmap = (Bitmap)last.Source!;
                Assert.AreEqual(new PixelSize(256, 128), lastBitmap.PixelSize);
                list.ScrollIntoView(0);
                Dispatcher.UIThread.RunJobs();
                var first = list.GetVisualDescendants().OfType<ChatMessageImage>()
                    .Single(x => ReferenceEquals(x.DataContext, history.First()) && x.IsEffectivelyVisible);
                Assert.IsNotNull(first.Source);
                Assert.AreNotSame(lastBitmap, last.Source);
                Assert.IsTrue(list.GetVisualDescendants().OfType<ChatMessageImage>()
                    .All(x => x.Source is null || x.IsEffectivelyVisible && !ReferenceEquals(x.DataContext, history.Last())));
                Assert.HasCount(80, history);
                Assert.AreSame(bytes, ((DeviceChatMessageItem)history.Last()).ImageBytes);

                viewModel.RefreshCurrentConversationView();
                viewModel.RefreshCurrentConversationView();
                var appended = DeviceChatMessageItem.CreateImage(bytes, true, DateTimeOffset.Now);
                history.Add(appended);
                Dispatcher.UIThread.RunJobs();
                Assert.AreSame(history, list.ItemsSource);
                Assert.IsNotNull(list.GetVisualDescendants().OfType<ChatMessageImage>()
                    .Single(x => ReferenceEquals(x.DataContext, appended) && x.IsEffectivelyVisible).Source);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [TestMethod]
    public async Task ChatImages_ReboundRow_DoesNotKeepStaleBitmapOrDecodeError()
    {
        await HeadlessTest.RunAsync(() =>
        {
            using var source = new OpenCvSharp.Mat(32, 32, OpenCvSharp.MatType.CV_8UC3, OpenCvSharp.Scalar.Black);
            OpenCvSharp.Cv2.ImEncode(".png", source, out var bytes);
            var image = DeviceChatMessageItem.CreateImage(bytes, false, DateTimeOffset.Now);
            var row = new ChatMessageImage { DataContext = image };
            Assert.IsNull(row.Source);
            var window = new Window { Width = 400, Height = 300, Content = row };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var first = row.Source;
                Assert.IsNotNull(first);
                row.DataContext = DeviceChatMessageItem.CreateImage([1, 2, 3], true, DateTimeOffset.Now);
                Assert.IsNull(row.Source);
                Assert.IsFalse(string.IsNullOrWhiteSpace(row.ErrorText));
                row.DataContext = image;
                Assert.IsNull(row.ErrorText);
                Assert.IsNotNull(row.Source);
                Assert.AreNotSame(first, row.Source);
                window.Content = null;
                Dispatcher.UIThread.RunJobs();
                Assert.IsNull(row.Source);
                Assert.AreSame(bytes, image.ImageBytes);
            }
            finally
            {
                window.Close();
            }
        });
    }

    private static FileTransferUpdatedEvent FileEvent(Guid transferId, FileTransferStatus status)
        => new("peer-1", transferId, FileTransferDirection.Download, status, "archive.zip", 50, 100,
            null, DateTimeOffset.UtcNow);

    [TestMethod]
    public Task TransferCard_ReleasesOwnedIconsOnReplacementAndShutdown() =>
        HeadlessTest.RunAsync(() =>
        {
            using var discovery = new FakeDiscoveryService(new DiscoveredDevice { Id = "peer-1", Name = "Phone" });
            var offer = FileEvent(Guid.NewGuid(), FileTransferStatus.WaitingForAccept) with { FileName = "README" };
            using var chat = new DeviceCommunicationPageViewModel(discovery, new FakeMessageAppService(offer),
                new FakeChatAttachmentStore(), new FakeChatPlatformService(), new FakeDeviceCommunicationSettings(),
                new FakeToastService(), postToUi: action => action());
            var card = (FileChatMessageItem)chat.CurrentMessages.Single();
            var first = new WriteableBitmap(new PixelSize(8, 8), new Vector(96, 96));
            var next = new WriteableBitmap(new PixelSize(8, 8), new Vector(96, 96));
            card.FileIcon = first;
            card.FileIcon = next;
            Assert.Throws<ObjectDisposedException>(() => { using var buffer = first.Lock(); });
            Assert.AreSame(next, card.FileIcon);
            chat.Dispose();
            Assert.IsNull(card.FileIcon);
            Assert.Throws<ObjectDisposedException>(() => { using var buffer = next.Lock(); });
        });

    [TestMethod]
    public async Task SaveAs_UsesLocalStagingInsteadOfOpeningProviderStream()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var source = Path.Combine(directory.FullName, "source.txt");
            var target = Path.Combine(directory.FullName, "saved.txt");
            await File.WriteAllTextAsync(source, "new");
            await File.WriteAllTextAsync(target, "previous");
            var store = new FakeChatAttachmentStore
            {
                SaveTarget = new ChatFileSaveTarget(target, target, _ => throw new IOException("Must not open directly"))
            };
            using var discovery = new FakeDiscoveryService();
            using var chat = new DeviceCommunicationPageViewModel(discovery, new FakeMessageAppService(), store,
                new FakeChatPlatformService(), new FakeDeviceCommunicationSettings(), new FakeToastService(), postToUi: action => action());
            var card = new FileChatMessageItem("source.txt", 3, false, DateTimeOffset.Now, source)
                { Status = FileTransferStatus.Completed };
            await chat.SaveAsFileCommand.ExecuteAsync(card);
            Assert.AreEqual("new", await File.ReadAllTextAsync(target));
            Assert.HasCount(2, directory.GetFiles());
        }
        finally { directory.Delete(true); }
    }

    [TestMethod]
    public async Task FileCard_DoubleTap_OpensOnlyCompletedFile()
    {
        await HeadlessTest.RunAsync(() =>
        {
            var path = Path.GetTempFileName();
            using var discovery = new FakeDiscoveryService(new DiscoveredDevice { Id = "peer-1", Name = "Phone" });
            var platform = new FakeChatPlatformService { CanOpenFile = true };
            using var viewModel = new DeviceCommunicationPageViewModel(discovery, new FakeMessageAppService(),
                new FakeChatAttachmentStore(), platform, new FakeDeviceCommunicationSettings(), new FakeToastService(),
                postToUi: action => action());
            var item = new FileChatMessageItem("received.zip", 100, false, DateTimeOffset.Now)
            {
                ConversationId = "peer-1", TrackingTransferId = Guid.NewGuid(), LocalFilePath = path,
                Status = FileTransferStatus.Completed
            };
            viewModel.Conversations.Single().Messages.Add(item);
            var page = new DeviceCommunicationPage { DataContext = viewModel };
            var window = new Window { Width = 500, Height = 600, Content = page };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var label = page.GetVisualDescendants().OfType<TextBlock>()
                    .Single(value => value.IsEffectivelyVisible && value.Text == item.FileName);
                var point = label.TranslatePoint(new Point(5, 5), window)!.Value;
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
                Assert.AreEqual(path, platform.OpenedFile);

                platform.OpenedFile = null;
                item.Status = FileTransferStatus.InProgress;
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
                Assert.IsNull(platform.OpenedFile);
            }
            finally
            {
                window.Close();
                File.Delete(path);
            }
        });
    }

    private sealed class FakeCommunicationRuntime : IMobileCommunicationRuntime
    {
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
    }

    private sealed class FakeDiscoveryService : IDeviceDiscoveryService
    {
        private readonly ObservableList<DiscoveredDevice> _source = [];
        private readonly ISynchronizedView<DiscoveredDevice, DiscoveredDevice> _view;

        public FakeDiscoveryService(params DiscoveredDevice[] devices)
        {
            foreach (var device in devices)
            {
                _source.Add(device);
            }

            _view = _source.CreateView(device => device);
            Devices = _view.ToNotifyCollectionChanged();
        }

        public NotifyCollectionChangedSynchronizedViewList<DiscoveredDevice> Devices { get; }
        public void AddDevice(DiscoveredDevice device) => _source.Add(device);
        public void RemoveDevice(DiscoveredDevice device) => _source.Remove(device);
        public Task StartAsync(CancellationToken token) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;

        public void Dispose()
        {
            Devices.Dispose();
            _view.Dispose();
        }
    }

    private sealed class FakeMessageAppService : IMessageAppService
    {
        public Exception? SendException { get; init; }
        public Exception? FileSendException { get; init; }
        public Channel<DeviceMessageEvent> Events { get; } = Channel.CreateUnbounded<DeviceMessageEvent>();
        public Func<ValueTask>? AcceptAction { get; init; }
        public (string DeviceId, Guid TransferId, string Target)? AcceptedTransfer { get; private set; }
        public Func<CancellationToken, ValueTask<Stream>>? AcceptedWriter { get; private set; }
        public (string DeviceId, Guid TransferId)? CancelledTransfer { get; private set; }
        private readonly DeviceMessageEvent? _incomingEvent;
        private readonly IncomingMessageDisplayMode? _displayMode;
        private readonly IReadOnlyList<DeviceMessageEvent>? _incomingEvents;
        private ChatDisplayContext _displayContext;
        private string? _selectedConversationId;
        private string? _requestedConversationId;

        public FakeMessageAppService(
            DeviceMessageEvent? incomingEvent = null,
            IncomingMessageDisplayMode? displayMode = null,
            IReadOnlyList<DeviceMessageEvent>? incomingEvents = null)
        {
            _incomingEvent = incomingEvent;
            _displayMode = displayMode;
            _incomingEvents = incomingEvents;
        }

        public TaskCompletionSource<(string DeviceId, FileChatMessage Message, byte[] Content)> FileSent { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ChatTransportPreference? LastChatTransportPreference { get; private set; }
        public ValueTask SendTextChatAsync(
            string deviceId,
            string text,
            CancellationToken cancellationToken = default,
            ChatTransportPreference transportPreference = ChatTransportPreference.Automatic)
        {
            LastChatTransportPreference = transportPreference;
            return SendException is { } exception ? ValueTask.FromException(exception) : ValueTask.CompletedTask;
        }
        public async ValueTask SendFileChatAsync(string deviceId, FileChatMessage message, Stream stream, CancellationToken cancellationToken = default)
        {
            if (FileSendException is { } failure) throw failure;
            await using var content = new MemoryStream();
            await stream.CopyToAsync(content, cancellationToken);
            FileSent.TrySetResult((deviceId, message, content.ToArray()));
        }
        public ValueTask SendImageChatAsync(string deviceId, ImageChatMessage message, Stream stream, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask AcceptFileAsync(string deviceId, Guid transferId, string savePath, CancellationToken cancellationToken = default)
        {
            AcceptedTransfer = (deviceId, transferId, savePath);
            return AcceptAction?.Invoke() ?? ValueTask.CompletedTask;
        }
        public ValueTask AcceptFileAsync(string deviceId, Guid transferId, string saveTarget, Func<CancellationToken, ValueTask<Stream>> openWriteStreamAsync, CancellationToken cancellationToken = default)
        {
            AcceptedTransfer = (deviceId, transferId, saveTarget);
            AcceptedWriter = openWriteStreamAsync;
            return AcceptAction?.Invoke() ?? ValueTask.CompletedTask;
        }
        public ValueTask RejectFileAsync(string deviceId, Guid transferId, string reason, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask CancelTransferAsync(string deviceId, Guid transferId, string reason, CancellationToken cancellationToken = default)
        {
            CancelledTransfer = (deviceId, transferId);
            return ValueTask.CompletedTask;
        }
        public async IAsyncEnumerable<DeviceMessageEvent> ReceiveAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (_incomingEvent is not null)
            {
                yield return _incomingEvent;
            }
            if (_incomingEvents is not null)
            {
                foreach (var incomingEvent in _incomingEvents) yield return incomingEvent;
            }

            await foreach (var incomingEvent in Events.Reader.ReadAllAsync(cancellationToken)) yield return incomingEvent;
        }

        public void UpdateDisplayContext(bool isMainWindowActive, bool isDeviceChatPageOpen, string? selectedConversationId)
        {
            _displayContext = new(isMainWindowActive, isDeviceChatPageOpen);
            _selectedConversationId = selectedConversationId;
        }
        public void RequestOpenConversation(string conversationId) => _requestedConversationId = conversationId;
        public string? GetRequestedConversationId() => _requestedConversationId;
        public void ClearRequestedConversationId() => _requestedConversationId = null;
        public IncomingMessageDisplayMode ResolveIncomingDisplayMode(string conversationId) =>
            ResolveIncomingDisplayMode(_displayContext.IsMainWindowActive, _displayContext.IsChatPageOpen,
                conversationId, _selectedConversationId);
        public IncomingMessageDisplayMode ResolveIncomingDisplayMode(bool isMainWindowActive, bool isDeviceChatPageOpen,
            string conversationId, string? selectedConversationId) => _displayMode ??
            (isMainWindowActive && isDeviceChatPageOpen && conversationId == selectedConversationId
                ? IncomingMessageDisplayMode.ShowInCurrentConversation : IncomingMessageDisplayMode.NotifyByToast);
    }

    private sealed class FakeChatPlatformService : IChatPlatformService
    {
        public ChatDisplayContext DisplayContext { get; set; } = new(true, true);
        public bool CanOpenFile { get; init; }
        public string? OpenedFile { get; set; }
        public void OpenFile(string path) => OpenedFile = path;
        public Task<string?> PromptTextAsync(string title, string prompt, string? initialValue) => Task.FromResult<string?>(null);
        public ChatDisplayContext GetDisplayContext(string? selectedConversationId) => DisplayContext;
    }

    private sealed class FakeChatAttachmentStore : IChatAttachmentStore
    {
        public ChatFileSaveTarget? SaveTarget { get; init; }
        public Task<IReadOnlyList<string>> Files { get; init; } = Task.FromResult<IReadOnlyList<string>>([]);
        public int IconRequests;
        public byte[]? GetFileIconPng(string path)
        {
            Interlocked.Increment(ref IconRequests);
            return null;
        }
        public Task<IReadOnlyList<string>> PickFilesToSendAsync(CancellationToken cancellationToken = default) => Files;

        public Task<ChatFileSaveTarget?> PickSaveTargetAsync(
            string suggestedFileName,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(SaveTarget);
        }
    }

    private sealed class FakeDeviceCommunicationSettings : Kitopia.Feature.DeviceCommunication.Discovery.IDeviceCommunicationSettings
    {
        public bool EnableLegacyDeviceCompatibility { get; set; }
        public bool CanEnableLegacyDeviceCompatibility { get; init; }
        public void EnableLegacyCompatibility() => EnableLegacyDeviceCompatibility = true;
        public string BroadcastName => "Fake";
        public string? GetCustomName(string publicKey) => null;
        public void SetCustomName(string publicKey, string name) { }
        public void RemoveCustomName(string publicKey) { }
    }

    private sealed class FakeToastService : IChatNotificationSink
    {
        public FakeToastService(bool incomingMessagesHandledExternally = false)
        {
            IncomingMessagesHandledExternally = incomingMessagesHandledExternally;
        }

        public TaskCompletionSource<(string Header, string Text)> NotificationShown { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool IncomingMessagesHandledExternally { get; }
        public int ShowCount { get; private set; }

        public Task ShowAsync(
            string header,
            string text,
            ChatNotificationKind kind = ChatNotificationKind.Information,
            bool persistent = false)
        {
            ShowCount++;
            NotificationShown.TrySetResult((header, text));
            return Task.CompletedTask;
        }
    }

    private static DiscoveryInfo CreateBluetoothAnnouncement()
    {
        var keys = DeviceDiscoverySignature.CreateKeyPair();
        var peer = new Kitopia.Feature.DeviceCommunication.Identity.DeviceIdentity(
            keys.PublicKey,
            keys.PrivateKey,
            DeviceDiscoverySignature.ComputePublicKeyHash(keys.PublicKey));
        var announcement = new DiscoveryInfo
        {
            MessageType = "announce",
            Version = "0.3",
            Id = peer.IdHash,
            PublicKey = peer.PublicKey,
            Name = "Nearby phone",
            OperatingSystem = "Android",
            TcpPort = 53317,
            TimestampUnixSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        };
        Assert.IsTrue(DeviceDiscoverySignature.TrySign(announcement, peer.PrivateKey, out var signature));
        announcement.Signature = signature;
        return announcement;
    }

    private sealed class FakeChatClipboardService : IChatClipboardService
    {
        public string? LastText { get; set; }

        public string[] Files { get; init; } = [];
        public ValueTask<ChatClipboardContent> ReadAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new ChatClipboardContent(LastText, null, Files));

        public ValueTask<bool> SetTextAsync(string text, CancellationToken cancellationToken = default)
        {
            LastText = text;
            return ValueTask.FromResult(true);
        }

        public ReadOnlyMemory<byte> LastImage { get; private set; }

        public ValueTask<bool> SetImageAsync(ReadOnlyMemory<byte> imagePng, CancellationToken cancellationToken = default)
        {
            LastImage = imagePng;
            return ValueTask.FromResult(true);
        }
    }
}
