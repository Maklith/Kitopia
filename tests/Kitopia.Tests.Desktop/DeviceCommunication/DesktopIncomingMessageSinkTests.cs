using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Kitopia.Desktop.Services;
using Kitopia.Feature.DeviceCommunication.Application;
using Kitopia.Feature.DeviceCommunication.Codecs;
using Kitopia.Feature.DeviceCommunication.Discovery;
using Kitopia.Feature.DeviceCommunication.Messages.Chat;
using Kitopia.Feature.DeviceCommunication.Sessions;
using Kitopia.Feature.DeviceCommunication.Transport;
using Microsoft.Extensions.DependencyInjection;
using ObservableCollections;
using PluginCore;

namespace KitopiaTest.DeviceCommunication;

[TestClass]
[DoNotParallelize]
public sealed class DesktopIncomingMessageSinkTests
{
    [TestMethod]
    public async Task TransferToast_ChatNotOpened_ProgressBurstUpdatesVisibleBarAndCompletes()
    {
        await HeadlessTest.RunAsync(async () =>
        {
            using var discovery = new FakeDiscoveryService();
            var buffer = new IncomingMessageBuffer();
            var messages = new MessageAppService(new MessageCodecRegistry(), null!, buffer, new FileTransferSessionStore());
            var toasts = new DesktopNotificationService();
            using var services = new ServiceCollection().AddSingleton<IMessageAppService>(messages).BuildServiceProvider();
            var sink = new DesktopIncomingMessageSink(buffer, discovery, toasts, null!, null!, services);
            var transferId = Guid.NewGuid();
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                await Task.Run(async () =>
                {
                    for (var bytes = 1; bytes <= 32; bytes++)
                    {
                        await sink.PublishEventAsync(TransferEvent("peer-1", transferId, FileTransferStatus.InProgress, bytes),
                            cancellation.Token);
                    }
                });
                Dispatcher.UIThread.RunJobs();
                // On a fullscreen desktop, the live transfer card is routed to the notification center.
                var suppressed = toasts.HasUnread;
                if (suppressed)
                {
                    Assert.IsTrue(toasts.ToggleInboxWindow());
                    Dispatcher.UIThread.RunJobs();
                }
                var window = GetField<Window?>(toasts, suppressed ? "_inboxWindow" : "_notificationWindow");
                Assert.IsNotNull(window);
                Assert.IsTrue(window.IsVisible);
                var progress = window.GetVisualDescendants().OfType<ProgressBar>().Single();
                Assert.AreEqual(32d, progress.Value);
                Assert.IsFalse(progress.IsIndeterminate);

                await Task.Run(async () => await sink.PublishEventAsync(
                    TransferEvent("peer-1", transferId, FileTransferStatus.Completed, 100), cancellation.Token));
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(100d, progress.Value);
                Assert.HasCount(1, window.GetVisualDescendants().OfType<ProgressBar>().ToArray());
            }
            finally
            {
                toasts.Shutdown();
            }
            return true;
        });
    }

    [TestMethod]
    public async Task TransferToast_ReturnToConversationWithoutProgress_ClosesAndCanReappearInBackground()
    {
        await HeadlessTest.RunAsync(async () =>
        {
            using var discovery = new FakeDiscoveryService();
            var messages = new FakeMessageAppService();
            var toasts = new RecordingToastService();
            using var services = new ServiceCollection().AddSingleton<IMessageAppService>(messages).BuildServiceProvider();
            var sink = new DesktopIncomingMessageSink(new IncomingMessageBuffer(), discovery, toasts, null!, null!, services);
            var transferId = Guid.NewGuid();
            await Task.Run(async () => await sink.PublishEventAsync(TransferEvent("peer-1", transferId, FileTransferStatus.InProgress)));
            Dispatcher.UIThread.RunJobs();
            var first = toasts.Handles.Single();
            Assert.AreEqual(50d, first.Progress);

            messages.UpdateDisplayContext(true, true, "peer-1");
            await first.Closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(1, first.CloseCount);

            messages.UpdateDisplayContext(false, true, "peer-1");
            await sink.PublishEventAsync(TransferEvent("peer-1", transferId, FileTransferStatus.InProgress, 75));
            var second = toasts.Handles.Last();
            Assert.HasCount(2, toasts.Handles);
            Assert.AreEqual(75d, second.Progress);
            Assert.AreEqual(0, second.CloseCount);

            messages.UpdateDisplayContext(true, true, "peer-1");
            await second.Closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(1, second.CloseCount);
            return true;
        });
    }

    [TestMethod]
    public async Task TransferToasts_ReturnToOneConversation_LeavesOtherConversationVisible()
    {
        await HeadlessTest.RunAsync(async () =>
        {
            using var discovery = new FakeDiscoveryService();
            var messages = new FakeMessageAppService();
            var toasts = new RecordingToastService();
            using var services = new ServiceCollection().AddSingleton<IMessageAppService>(messages).BuildServiceProvider();
            var sink = new DesktopIncomingMessageSink(new IncomingMessageBuffer(), discovery, toasts, null!, null!, services);
            await sink.PublishEventAsync(TransferEvent("peer-1", Guid.NewGuid(), FileTransferStatus.InProgress));
            await sink.PublishEventAsync(TransferEvent("peer-2", Guid.NewGuid(), FileTransferStatus.InProgress));

            messages.UpdateDisplayContext(true, true, "peer-1");
            await toasts.Handles[0].Closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(0, toasts.Handles[1].CloseCount);

            messages.UpdateDisplayContext(true, true, "peer-2");
            await toasts.Handles[1].Closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            return true;
        });
    }

    [TestMethod]
    [DataRow(FileTransferStatus.InProgress)]
    [DataRow(FileTransferStatus.Completed)]
    [DataRow(FileTransferStatus.Rejected)]
    [DataRow(FileTransferStatus.Cancelled)]
    [DataRow(FileTransferStatus.Failed)]
    [DataRow(FileTransferStatus.Timeout)]
    public async Task TransferToast_EventAfterReturningToConversation_ClosesWithoutNewNotification(FileTransferStatus status)
    {
        await HeadlessTest.RunAsync(async () =>
        {
            using var discovery = new FakeDiscoveryService();
            var messages = new FakeMessageAppService();
            var toasts = new RecordingToastService();
            using var services = new ServiceCollection().AddSingleton<IMessageAppService>(messages).BuildServiceProvider();
            var sink = new DesktopIncomingMessageSink(new IncomingMessageBuffer(), discovery, toasts, null!, null!, services);
            var transferId = Guid.NewGuid();
            await sink.PublishEventAsync(TransferEvent("peer-1", transferId, FileTransferStatus.InProgress));

            messages.UpdateDisplayContext(true, true, "peer-1");
            await sink.PublishEventAsync(TransferEvent("peer-1", transferId, status));

            var handle = toasts.Handles.Single();
            Assert.AreEqual(1, handle.CloseCount);
            Assert.AreEqual(0, handle.CompleteCount);
            Assert.AreEqual(0, handle.FailCount);
            Assert.HasCount(0, toasts.Requests);
            return true;
        });
    }

    [TestMethod]
    [DataRow(FileTransferStatus.Completed, FileTransferDirection.Download)]
    [DataRow(FileTransferStatus.Rejected, FileTransferDirection.Download)]
    [DataRow(FileTransferStatus.Cancelled, FileTransferDirection.Download)]
    [DataRow(FileTransferStatus.Cancelled, FileTransferDirection.Upload)]
    [DataRow(FileTransferStatus.Failed, FileTransferDirection.Download)]
    [DataRow(FileTransferStatus.Timeout, FileTransferDirection.Download)]
    public async Task TransferToast_TerminalEventInBackground_EndsProgress(FileTransferStatus status, FileTransferDirection direction)
    {
        await HeadlessTest.RunAsync(async () =>
        {
            using var discovery = new FakeDiscoveryService();
            var messages = new FakeMessageAppService();
            var toasts = new RecordingToastService();
            using var services = new ServiceCollection().AddSingleton<IMessageAppService>(messages).BuildServiceProvider();
            var sink = new DesktopIncomingMessageSink(new IncomingMessageBuffer(), discovery, toasts, null!, null!, services);
            var transferId = Guid.NewGuid();
            await sink.PublishEventAsync(TransferEvent("peer-1", transferId, FileTransferStatus.InProgress));
            await sink.PublishEventAsync(TransferEvent("peer-1", transferId, status) with { Direction = direction });

            var handle = toasts.Handles.Single();
            Assert.AreEqual(status == FileTransferStatus.Cancelled ? 1 : 0, handle.CloseCount);
            Assert.AreEqual(status == FileTransferStatus.Completed ? 1 : 0, handle.CompleteCount);
            Assert.AreEqual(status is FileTransferStatus.Rejected or FileTransferStatus.Failed or FileTransferStatus.Timeout ? 1 : 0,
                handle.FailCount);
            Assert.HasCount(0, toasts.Requests);
            return true;
        });
    }

    [TestMethod]
    [DataRow(FileTransferStatus.Accepted)]
    [DataRow(FileTransferStatus.InProgress)]
    [DataRow(FileTransferStatus.Completed)]
    [DataRow(FileTransferStatus.Rejected)]
    [DataRow(FileTransferStatus.Cancelled)]
    [DataRow(FileTransferStatus.Failed)]
    [DataRow(FileTransferStatus.Timeout)]
    public async Task FileOffer_ReturnToConversationThenLeaveWaiting_DismissesOnlyMatchingOffer(FileTransferStatus status)
    {
        await HeadlessTest.RunAsync(async () =>
        {
            using var discovery = new FakeDiscoveryService();
            var messages = new FakeMessageAppService();
            using var services = new ServiceCollection().AddSingleton<IMessageAppService>(messages).BuildServiceProvider();
            var toasts = new DesktopNotificationService();
            var sink = new DesktopIncomingMessageSink(new IncomingMessageBuffer(), discovery, toasts, null!, null!, services);
            try
            {
                var offer = TransferEvent("peer-1", Guid.NewGuid(), FileTransferStatus.WaitingForAccept);
                await sink.PublishEventAsync(offer);
                var items = GetField<Dictionary<Guid, NotificationItemViewModel>>(toasts, "_items");
                var first = items.Values.Single();
                var pending = GetField<Dictionary<Guid, TaskCompletionSource<bool>>>(toasts, "_dismissedTcsMap");
                var dismissed = pending[first.Id].Task;
                await sink.PublishEventAsync(offer);
                await sink.PublishEventAsync(offer with { TransferId = Guid.NewGuid() });
                await sink.PublishEventAsync(offer with { ConversationId = "peer-2" });
                Assert.HasCount(3, items);
                Assert.IsFalse(dismissed.IsCompleted);

                messages.UpdateDisplayContext(true, true, "peer-1");
                await sink.PublishEventAsync(offer with { Status = status });
                await dismissed.WaitAsync(TimeSpan.FromSeconds(5));

                Assert.IsFalse(items.ContainsKey(first.Id));
                Assert.HasCount(2, items);
                Assert.HasCount(2, pending);
                Assert.IsTrue(items.Values.All(item => item.HasActions && !item.IsClosing));
            }
            finally
            {
                toasts.Shutdown();
            }
        });
    }

    [TestMethod]
    public async Task FileOffer_PeerCancelsThenReusesId_OldDismissalDoesNotOrphanNewOffer()
    {
        await HeadlessTest.RunAsync(async () =>
        {
            using var discovery = new FakeDiscoveryService();
            using var services = new ServiceCollection().AddSingleton<IMessageAppService>(new FakeMessageAppService()).BuildServiceProvider();
            var toasts = new DesktopNotificationService();
            var sink = new DesktopIncomingMessageSink(new IncomingMessageBuffer(), discovery, toasts, null!, null!, services);
            var id = Guid.NewGuid();
            try
            {
                var offer = new FileOfferChatMessage("peer", id, "archive.zip", 100, null);
                await sink.PublishAsync(offer);
                var items = GetField<Dictionary<Guid, NotificationItemViewModel>>(toasts, "_items");
                var pending = GetField<Dictionary<Guid, TaskCompletionSource<bool>>>(toasts, "_dismissedTcsMap");
                var oldDismissed = pending.Values.Single().Task;
                await sink.PublishAsync(new FileCancelChatMessage("peer", id, "cancelled"));
                await sink.PublishAsync(offer);
                await oldDismissed.WaitAsync(TimeSpan.FromSeconds(5));
                // Let the old notification's UI continuations release their ownership before the next update.
                var replacement = await Dispatcher.UIThread.InvokeAsync(() => items.Values.Single(), DispatcherPriority.Background);
                Assert.IsTrue(replacement.HasActions);
                var replacementDismissed = pending[replacement.Id].Task;

                await sink.PublishEventAsync(TransferEvent("peer", id, FileTransferStatus.InProgress));
                await replacementDismissed.WaitAsync(TimeSpan.FromSeconds(5));
                var progress = items.Values.Single();
                Assert.IsTrue(progress.ShowProgress);
                Assert.AreEqual(50d, progress.ProgressPercent);
                Assert.IsFalse(progress.IsClosing);
            }
            finally
            {
                try
                {
                    await sink.PublishEventAsync(TransferEvent("peer", id, FileTransferStatus.Cancelled));
                }
                finally
                {
                    toasts.Shutdown();
                }
            }
        });
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task FileOffer_AcceptFromToast_UsesPathForLocalTargetAndStreamForUri(bool local)
    {
        await HeadlessTest.RunAsync(async () =>
        {
            using var discovery = new FakeDiscoveryService();
            var messages = new FakeMessageAppService();
            using var services = new ServiceCollection().AddSingleton<IMessageAppService>(messages).BuildServiceProvider();
            var toasts = new RecordingToastService();
            var target = new ChatFileSaveTarget(
                local ? "archive.zip" : "content://downloads/archive.zip",
                local ? Path.Combine(Path.GetTempPath(), "archive.zip") : null,
                _ => throw new InvalidOperationException("The toast must not open the destination."));
            var sink = new DesktopIncomingMessageSink(new IncomingMessageBuffer(), discovery, toasts, null!,
                new FakeAttachmentStore(target), services);
            var offer = TransferEvent("peer", Guid.NewGuid(), FileTransferStatus.WaitingForAccept);
            await sink.PublishEventAsync(offer);
            toasts.Requests.Single().Actions.Single(action => action.IsPrimary).Callback!();

            var accepted = messages.Accepted.Single();
            Assert.AreEqual(offer.ConversationId, accepted.DeviceId);
            Assert.AreEqual(offer.TransferId, accepted.TransferId);
            Assert.AreEqual(target.LocalPath ?? target.DisplayPath, accepted.Path);
            Assert.AreSame(local ? null : target.OpenWriteAsync, accepted.OpenWrite);
        });
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task FileOffer_DismissOrRejectWithoutTransferUpdate_ReleasesOwnership(bool reject)
    {
        await HeadlessTest.RunAsync(async () =>
        {
            using var discovery = new FakeDiscoveryService();
            var messages = new FakeMessageAppService();
            using var services = new ServiceCollection().AddSingleton<IMessageAppService>(messages).BuildServiceProvider();
            var toasts = new DesktopNotificationService();
            var sink = new DesktopIncomingMessageSink(new IncomingMessageBuffer(), discovery, toasts, null!, null!, services);
            try
            {
                var offer = TransferEvent("peer", Guid.NewGuid(), FileTransferStatus.WaitingForAccept);
                await sink.PublishEventAsync(offer);
                var item = GetField<Dictionary<Guid, NotificationItemViewModel>>(toasts, "_items").Values.Single();
                var dismissed = GetField<Dictionary<Guid, TaskCompletionSource<bool>>>(toasts, "_dismissedTcsMap")[item.Id].Task;
                if (reject) item.Actions[1].Command.Execute(null);
                else item.DismissCommand.Execute(null);
                await dismissed.WaitAsync(TimeSpan.FromSeconds(5));
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    Assert.HasCount(0, GetField<Dictionary<(string, Guid), CancellationTokenSource>>(sink, "_incomingOfferToasts"));
                    Assert.AreEqual(reject ? offer.TransferId : (Guid?)null, messages.RejectedTransferId);
                }, DispatcherPriority.Background);
            }
            finally
            {
                toasts.Shutdown();
            }
        });
    }

    private static T GetField<T>(object instance, string name) =>
        (T)instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(instance)!;

    private static FileTransferUpdatedEvent TransferEvent(string conversationId, Guid transferId, FileTransferStatus status,
        long bytesTransferred = 50) => new(conversationId, transferId, FileTransferDirection.Download, status,
        "archive.zip", bytesTransferred, 100, null, DateTimeOffset.UtcNow);

    private sealed class RecordingProgressHandle : PluginCore.Notifications.INotificationProgress
    {
        public double? Progress { get; private set; }
        public int CloseCount { get; private set; }
        public int CompleteCount { get; private set; }
        public int FailCount { get; private set; }
        public TaskCompletionSource Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Report(double? percent = null, string? body = null, string? title = null, bool? isIndeterminate = null)
            => Progress = percent;

        public void Complete(string? body = null, string? title = null, TimeSpan? duration = null) => CompleteCount++;
        public void Fail(string? body = null, string? title = null, TimeSpan? duration = null) => FailCount++;
        public void Dismiss()
        {
            CloseCount++;
            Closed.TrySetResult();
        }
    }

    private sealed class RecordingToastService : PluginCore.Notifications.INotificationService
    {
        public List<RecordingProgressHandle> Handles { get; } = [];
        public List<PluginCore.Notifications.NotificationMessage> Requests { get; } = [];
        public Task NotifyAsync(string title, string body,
            PluginCore.Notifications.NotificationSeverity severity = PluginCore.Notifications.NotificationSeverity.Info) =>
            throw new NotSupportedException();
        public Task NotifyAsync(PluginCore.Notifications.NotificationMessage message)
        {
            Requests.Add(message);
            return Task.CompletedTask;
        }
        public PluginCore.Notifications.INotificationProgress StartProgress(string title, string body,
            PluginCore.Notifications.NotificationSeverity severity = PluginCore.Notifications.NotificationSeverity.Info,
            double initialPercent = 0, bool isIndeterminate = false)
        {
            var handle = new RecordingProgressHandle();
            Handles.Add(handle);
            return handle;
        }
    }

    private sealed class FakeDiscoveryService : IDeviceDiscoveryService
    {
        private readonly ISynchronizedView<DiscoveredDevice, DiscoveredDevice> _devices =
            new ObservableList<DiscoveredDevice>().CreateView(device => device);

        public FakeDiscoveryService() => Devices = _devices.ToNotifyCollectionChanged();
        public NotifyCollectionChangedSynchronizedViewList<DiscoveredDevice> Devices { get; }
        public Task StartAsync(CancellationToken token) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
        public void Dispose()
        {
            Devices.Dispose();
            _devices.Dispose();
        }
    }

    private sealed class FakeAttachmentStore(ChatFileSaveTarget target) : IChatAttachmentStore
    {
        public Task<IReadOnlyList<string>> PickFilesToSendAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<ChatFileSaveTarget?> PickSaveTargetAsync(string suggestedFileName, CancellationToken cancellationToken = default)
            => Task.FromResult<ChatFileSaveTarget?>(target);
    }

    private sealed class FakeMessageAppService : IMessageAppService
    {
        private string? _currentConversationId;
        public void UpdateDisplayContext(bool isMainWindowActive, bool isDeviceChatPageOpen, string? selectedConversationId)
            => _currentConversationId = isMainWindowActive && isDeviceChatPageOpen ? selectedConversationId : null;
        public IncomingMessageDisplayMode ResolveIncomingDisplayMode(string conversationId)
            => conversationId == _currentConversationId ? IncomingMessageDisplayMode.ShowInCurrentConversation : IncomingMessageDisplayMode.NotifyByToast;
        public IncomingMessageDisplayMode ResolveIncomingDisplayMode(bool isMainWindowActive, bool isDeviceChatPageOpen,
            string conversationId, string? selectedConversationId) => throw new NotSupportedException();
        public ValueTask SendTextChatAsync(
            string deviceId,
            string text,
            CancellationToken cancellationToken = default,
            ChatTransportPreference transportPreference = ChatTransportPreference.Automatic)
            => throw new NotSupportedException();
        public ValueTask SendFileChatAsync(string deviceId, FileChatMessage message, Stream stream, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public ValueTask SendImageChatAsync(string deviceId, ImageChatMessage message, Stream stream, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public List<(string DeviceId, Guid TransferId, string Path, Func<CancellationToken, ValueTask<Stream>>? OpenWrite)> Accepted { get; } = [];
        public ValueTask AcceptFileAsync(string deviceId, Guid transferId, string savePath, CancellationToken cancellationToken = default)
        {
            Accepted.Add((deviceId, transferId, savePath, null));
            return ValueTask.CompletedTask;
        }
        public ValueTask AcceptFileAsync(string deviceId, Guid transferId, string displayPath,
            Func<CancellationToken, ValueTask<Stream>> openWriteStreamAsync, CancellationToken cancellationToken = default)
        {
            Accepted.Add((deviceId, transferId, displayPath, openWriteStreamAsync));
            return ValueTask.CompletedTask;
        }
        public Guid? RejectedTransferId { get; private set; }
        public ValueTask RejectFileAsync(string deviceId, Guid transferId, string reason, CancellationToken cancellationToken = default)
        {
            RejectedTransferId = transferId;
            return ValueTask.CompletedTask;
        }
        public ValueTask CancelTransferAsync(string deviceId, Guid transferId, string reason, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public IAsyncEnumerable<DeviceMessageEvent> ReceiveAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public void RequestOpenConversation(string conversationId) => throw new NotSupportedException();
        public string? GetRequestedConversationId() => null;
        public void ClearRequestedConversationId() { }
    }
}
