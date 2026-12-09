using System.Net;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Kitopia.Feature.Avalonia.DeviceCommunication.ViewModels;
using Kitopia.Feature.Avalonia.DeviceCommunication.Views;
using Kitopia.Feature.DeviceCommunication.Application;
using Kitopia.Feature.DeviceCommunication.Discovery;
using Kitopia.Feature.DeviceCommunication.Messages.Chat;
using Kitopia.Feature.DeviceCommunication.Transport;
using Kitopia.Feature.Localization;
using ObservableCollections;

namespace KitopiaTest.DeviceCommunication;

[TestClass]
[DoNotParallelize]
public sealed class DeviceListLayoutTests
{
    public TestContext TestContext { get; set; } = null!;

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<Kitopia.Desktop.App>()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia();

    [TestMethod]
    [DataRow("zh-CN", false)]
    [DataRow("zh-CN", true)]
    [DataRow("en-US", false)]
    public async Task DeviceList_SelectedAndHoveredCards_HaveSingleCardBoundaryAndFitViewport(string language, bool dark)
    {
        await using var session = HeadlessUnitTestSession.StartNew(typeof(DeviceListLayoutTests));
        await session.Dispatch(async () =>
        {
            var originalLanguage = Lang.Current.Language;
            var originalTheme = Application.Current!.RequestedThemeVariant;
            var themeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
            Lang.Current.UseLanguage(language);
            Application.Current.RequestedThemeVariant = themeVariant;

            using var discovery = new FakeDiscoveryService(
                new DiscoveredDevice
                {
                    Id = "peer-1",
                    Name = "MakesYTs",
                    OperatingSystem = "Android",
                    Ipv4Address = IPAddress.Parse("192.168.50.15"),
                    Ipv6Address = IPAddress.Parse("fe80::f51f:dcca:9682:f7ee%20"),
                    TcpPort = 53317,
                    DiscoveryProtocolVersion = DeviceDiscoveryService.CurrentProtocolVersion
                },
                new DiscoveredDevice
                {
                    Id = "peer-2",
                    Name = "Workstation-With-A-Very-Long-Device-Name-For-Layout-Check",
                    OperatingSystem = "Windows",
                    Ipv4Address = IPAddress.Parse("192.168.50.22"),
                    TcpPort = 53317,
                    HasBluetooth = true,
                    DiscoveryProtocolVersion = DeviceDiscoveryService.CurrentProtocolVersion
                },
                new DiscoveredDevice
                {
                    Id = "peer-3",
                    Name = "Legacy Laptop",
                    OperatingSystem = "Windows",
                    Ipv4Address = IPAddress.Parse("192.168.50.33"),
                    TcpPort = 53317,
                    DiscoveryProtocolVersion = new Version(0, 1)
                },
                new DiscoveredDevice
                {
                    Id = "peer-4",
                    Name = "Nearby Phone BLE",
                    OperatingSystem = "iOS",
                    HasBluetooth = true
                });

            using var viewModel = new DeviceCommunicationPageViewModel(
                discovery,
                new FakeMessageAppService(),
                new FakeChatAttachmentStore(),
                new FakeChatPlatformService(),
                new FakeDeviceCommunicationSettings { CanEnableLegacyDeviceCompatibility = true },
                new FakeToastService(),
                postToUi: action => action());

            var first = viewModel.Conversations.Single(item => item.DeviceId == "peer-1");
            first.SetLastMessage("cece", DateTimeOffset.Now);
            viewModel.SelectedConversation = first;

            var second = viewModel.Conversations.Single(item => item.DeviceId == "peer-2");
            second.SetLastMessage("Hello from Workstation with a long preview message that should trim cleanly", DateTimeOffset.Now.AddMinutes(-5));
            second.UnreadCount = 3;

            var fourth = viewModel.Conversations.Single(item => item.DeviceId == "peer-4");
            fourth.IsOnline = false;

            var page = new DeviceCommunicationPage { DataContext = viewModel };
            var window = new Window
            {
                Width = 1040,
                Height = 920,
                Background = (IBrush)Application.Current.FindResource(themeVariant, "SemiColorBackground0")!,
                Content = page
            };

            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();

                var listBox = page.GetVisualDescendants().OfType<ListBox>().Single();
                Assert.IsTrue(listBox.Classes.Contains("device-list"));

                var listItems = listBox.GetVisualDescendants().OfType<ListBoxItem>().ToArray();
                Assert.HasCount(4, listItems);

                var selectedItem = listItems.Single(item => ReferenceEquals(item.DataContext, first));
                var hoverItem = listItems.Single(item => ReferenceEquals(item.DataContext, second));
                var hoverPoint = hoverItem.TranslatePoint(new Point(hoverItem.Bounds.Width / 2, hoverItem.Bounds.Height / 2), window)!.Value;
                window.MouseMove(hoverPoint);
                await Task.Delay(250);
                Dispatcher.UIThread.RunJobs();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();

                using var frame = window.CaptureRenderedFrame();
                Assert.IsNotNull(frame);
                var screenshotDirectory = Path.Combine(AppContext.BaseDirectory, "TestResults", "device-list-layout");
                Directory.CreateDirectory(screenshotDirectory);
                var screenshot = Path.Combine(screenshotDirectory, $"device-list-{language}-{dark}.png");
                frame.Save(screenshot, PngBitmapEncoderOptions.Default);
                TestContext.AddResultFile(screenshot);

                Assert.IsTrue(hoverItem.IsPointerOver, "Hovered device item should be in pointerover state.");
                Assert.IsTrue(selectedItem.IsSelected, "Selected device item should be selected.");

                foreach (var item in listItems)
                {
                    Assert.AreEqual(new Thickness(0), item.Padding);
                    var presenter = item.GetVisualDescendants().OfType<ContentPresenter>()
                        .First(p => p.Name == "PART_ContentPresenter");
                    Assert.IsTrue(presenter.Background is null or ISolidColorBrush { Color.A: 0 },
                        "Outer ListBoxItem ContentPresenter background must stay transparent.");

                    var card = item.GetVisualDescendants().OfType<Border>()
                        .Single(b => b.Name == "DeviceCardBorder");
                    Assert.AreEqual(item.Bounds.Width, card.Bounds.Width, 0.5,
                        "Card width must match ListBoxItem width without outer padding.");

                    foreach (var control in card.GetVisualDescendants().OfType<Control>()
                                 .Where(c => c.IsEffectivelyVisible && c is TextBlock or Label or Border))
                    {
                        var pos = control.TranslatePoint(default, card)!.Value;
                        Assert.IsTrue(pos.X >= -0.5 && pos.X + control.Bounds.Width <= card.Bounds.Width + 0.5,
                            $"{control.GetType().Name} exceeds device card width.");
                    }
                }

                var selectedCard = selectedItem.GetVisualDescendants().OfType<Border>()
                    .Single(b => b.Name == "PART_CardBorder");
                var selectedIndicator = selectedItem.GetVisualDescendants().OfType<Border>()
                    .Single(b => b.Name == "PART_SelectionIndicator");
                var selectedTint = selectedItem.GetVisualDescendants().OfType<Border>()
                    .Single(b => b.Name == "PART_SelectionTint");
                var selectedBorder = selectedItem.GetVisualDescendants().OfType<Border>()
                    .Single(b => b.Name == "PART_SelectionBorder");
                Assert.AreEqual(1d, selectedIndicator.Opacity, 0.05);
                Assert.IsTrue(selectedTint.Opacity > 0.01);
                Assert.IsTrue(selectedBorder.Opacity > 0.5);
                Assert.AreEqual(selectedItem.Bounds.Width, selectedCard.Bounds.Width, 0.5);

                var hoveredIndicator = hoverItem.GetVisualDescendants().OfType<Border>()
                    .Single(b => b.Name == "PART_SelectionIndicator");
                var hoveredCard = hoverItem.GetVisualDescendants().OfType<Border>()
                    .Single(b => b.Name == "PART_CardBorder");
                Assert.AreEqual(0d, hoveredIndicator.Opacity, 0.05);
                Assert.AreEqual(
                    page.FindResource(themeVariant, "KitopiaDeviceCardPointeroverBackground"),
                    hoveredCard.Background);
                return true;
            }
            finally
            {
                window.Close();
                Lang.Current.UseLanguage(originalLanguage);
                Application.Current.RequestedThemeVariant = originalTheme;
            }
        }, CancellationToken.None);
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
        public Channel<DeviceMessageEvent> Events { get; } = Channel.CreateUnbounded<DeviceMessageEvent>();

        public ValueTask SendTextChatAsync(
            string deviceId,
            string text,
            CancellationToken cancellationToken = default,
            ChatTransportPreference transportPreference = ChatTransportPreference.Automatic) => ValueTask.CompletedTask;

        public ValueTask SendFileChatAsync(string deviceId, FileChatMessage message, Stream stream, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask SendImageChatAsync(string deviceId, ImageChatMessage message, Stream stream, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask AcceptFileAsync(string deviceId, Guid transferId, string savePath, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask AcceptFileAsync(string deviceId, Guid transferId, string saveTarget, Func<CancellationToken, ValueTask<Stream>> openWriteStreamAsync, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask RejectFileAsync(string deviceId, Guid transferId, string reason, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask CancelTransferAsync(string deviceId, Guid transferId, string reason, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public async IAsyncEnumerable<DeviceMessageEvent> ReceiveAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (var incomingEvent in Events.Reader.ReadAllAsync(cancellationToken))
            {
                yield return incomingEvent;
            }
        }

        public void UpdateDisplayContext(bool isMainWindowActive, bool isDeviceChatPageOpen, string? selectedConversationId) { }
        public void RequestOpenConversation(string conversationId) { }
        public string? GetRequestedConversationId() => null;
        public void ClearRequestedConversationId() { }
        public IncomingMessageDisplayMode ResolveIncomingDisplayMode(string conversationId) => IncomingMessageDisplayMode.NotifyByToast;
        public IncomingMessageDisplayMode ResolveIncomingDisplayMode(bool isMainWindowActive, bool isDeviceChatPageOpen, string conversationId, string? selectedConversationId) =>
            IncomingMessageDisplayMode.NotifyByToast;
    }

    private sealed class FakeChatPlatformService : IChatPlatformService
    {
        public ChatDisplayContext DisplayContext => new(true, true);
        public bool CanOpenFile => false;
        public void OpenFile(string path) { }
        public Task<string?> PromptTextAsync(string title, string prompt, string? initialValue) => Task.FromResult<string?>(null);
        public ChatDisplayContext GetDisplayContext(string? selectedConversationId) => DisplayContext;
    }

    private sealed class FakeChatAttachmentStore : IChatAttachmentStore
    {
        public Task<IReadOnlyList<string>> PickFilesToSendAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);

        public Task<ChatFileSaveTarget?> PickSaveTargetAsync(string suggestedFileName, CancellationToken cancellationToken = default) =>
            Task.FromResult<ChatFileSaveTarget?>(null);
    }

    private sealed class FakeDeviceCommunicationSettings : IDeviceCommunicationSettings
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
        public bool IncomingMessagesHandledExternally => false;
        public Task ShowAsync(string header, string text, ChatNotificationKind kind = ChatNotificationKind.Information, bool persistent = false) =>
            Task.CompletedTask;
    }
}
