using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Kitopia.Feature.Localization;
using Kitopia.Feature.DeviceCommunication.Application;
using Kitopia.Feature.DeviceCommunication.Diagnostics;
using Kitopia.Feature.DeviceCommunication.Discovery;
using Kitopia.Feature.DeviceCommunication.Messages.Chat;
using Kitopia.Feature.DeviceCommunication.Transport;
using Serilog;

namespace Kitopia.Feature.Avalonia.DeviceCommunication.ViewModels;

public partial class DeviceCommunicationPageViewModel : ObservableObject, IDisposable {
    private static readonly ILogger Logger = Log.ForContext<DeviceCommunicationPageViewModel>();
    private readonly IDeviceDiscoveryService _deviceDiscoveryService;
    private readonly IMessageAppService _messageAppService;
    private readonly IChatAttachmentStore _attachmentStore;
    private readonly IChatClipboardService? _clipboardService;
    private readonly IChatPlatformService _platform;
    private readonly IDeviceCommunicationSettings _settings;
    private readonly IBluetoothTextChatService? _bluetooth;
    private BluetoothDiscoveryStatus _bluetoothStatus = BluetoothDiscoveryStatus.Unsupported;
    private bool _bluetoothSettingFailed;
    private readonly bool _autoSelectFirstConversation;
    private readonly IChatNotificationSink _notificationSink;
    private readonly Action<Action> _postToUi;
    private readonly CancellationTokenSource _receiveCancellation = new();
    private readonly Task _receiveTask;
    private readonly DispatcherTimer _displayContextSyncTimer;
    private readonly DispatcherTimer _messageListAutoScrollTimer;
    private readonly Dictionary<string, DeviceConversationItem> _conversationLookup = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DiscoveredDevice> _trackedDevices = new(StringComparer.Ordinal);
    private readonly ObservableCollection<object> _emptyMessages = [];
    private readonly Dictionary<Guid, CancellationTokenSource> _fileSendCancellations = new();
    private int _messageListVersion;
    private bool _disposed;
    private bool _legacyCompatibilityEnabled;

    public ObservableCollection<DeviceConversationItem> Conversations { get; } = [];

    public ObservableCollection<object> CurrentMessages =>
        SelectedConversation?.Messages ?? _emptyMessages;

    public string CurrentConversationTitle => SelectedConversation?.DisplayName ?? Lang.Get("lang.kitopia.device_chat");

    public string CurrentConversationSubtitle => SelectedConversation is null
        ? Lang.Get("lang.kitopia.select_a_device_to_start_chatting")
        : $"{SelectedConversation.StatusText} · {SelectedConversation.AddressSummaryText}";

    public bool HasConversationSelected => SelectedConversation is not null;
    public bool CanChooseChatTransport => SelectedConversation is { } conversation &&
        ((conversation.HasBluetooth && conversation.HasLocalNetworkEndpoint) ||
         conversation.ChatTransportPreference != ChatTransportPreference.Automatic);
    public int ChatTransportPreferenceIndex {
        get => (int)(SelectedConversation?.ChatTransportPreference ?? ChatTransportPreference.Automatic);
        set {
            if (SelectedConversation is not { } conversation || value is < 0 or > 2) return;
            var preference = (ChatTransportPreference)value;
            if (conversation.ChatTransportPreference == preference) return;
            conversation.ChatTransportPreference = preference;
            OnPropertyChanged(nameof(CanChooseChatTransport));
            OnPropertyChanged(nameof(CurrentConversationSubtitle));
        }
    }
    public bool ShowConversationPlaceholder => !HasConversationSelected;
    public bool HasConversations => Conversations.Count > 0;
    public bool HasNoConversations => !HasConversations;

    public int MessageListVersion {
        get => _messageListVersion;
        private set => SetProperty(ref _messageListVersion, value);
    }

    private int _messageViewRefreshVersion;
    public int MessageViewRefreshVersion {
        get => _messageViewRefreshVersion;
        private set => SetProperty(ref _messageViewRefreshVersion, value);
    }

    public DeviceCommunicationPageViewModel(
        IDeviceDiscoveryService deviceDiscoveryService,
        IMessageAppService messageAppService,
        IChatAttachmentStore attachmentStore,
        IChatPlatformService platform,
        IDeviceCommunicationSettings settings,
        IChatNotificationSink notificationSink,
        IChatClipboardService? clipboardService = null,
        bool autoSelectFirstConversation = true,
        Action<Action>? postToUi = null,
        IBluetoothTextChatService? bluetooth = null) {
        _deviceDiscoveryService = deviceDiscoveryService;
        _messageAppService = messageAppService;
        _attachmentStore = attachmentStore;
        _platform = platform;
        _settings = settings;
        _bluetooth = bluetooth;
        _legacyCompatibilityEnabled = settings.EnableLegacyDeviceCompatibility;
        _clipboardService = clipboardService;
        _notificationSink = notificationSink;
        _autoSelectFirstConversation = autoSelectFirstConversation;
        _postToUi = postToUi ?? PostToAvaloniaUiThread;
        _displayContextSyncTimer = new DispatcherTimer {
            Interval = TimeSpan.FromMilliseconds(300)
        };
        _displayContextSyncTimer.Tick += (_, _) => SyncDisplayContext();
        _messageListAutoScrollTimer = new DispatcherTimer {
            Interval = TimeSpan.FromMilliseconds(120)
        };
        _messageListAutoScrollTimer.Tick += (_, _) => {
            _messageListAutoScrollTimer.Stop();
            MessageListVersion++;
        };

        _deviceDiscoveryService.Devices.CollectionChanged += OnDiscoveredDevicesCollectionChanged;
        Lang.Current.PropertyChanged += OnLanguageChanged;
        SyncConversationsFromDiscovery();
        _receiveTask = RunReceiveLoopAsync(_receiveCancellation.Token);
        _displayContextSyncTimer.Start();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanChooseChatTransport), nameof(ChatTransportPreferenceIndex))]
    private DeviceConversationItem? _selectedConversation;

    private void OnLanguageChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(Lang.Language)) return;
        _postToUi(() =>
        {
            if (_disposed) return;
            OnPropertyChanged(nameof(CurrentConversationTitle));
            OnPropertyChanged(nameof(CurrentConversationSubtitle));
            OnPropertyChanged(nameof(BluetoothStatusText));
            foreach (var conversation in Conversations)
            {
                conversation.RefreshLanguage();
                foreach (var message in conversation.Messages)
                {
                    if (message is FileChatMessageItem file) file.RefreshLanguage();
                    else if (message is DeviceChatMessageItem chat) chat.RefreshLanguage();
                }
            }
        });
    }

    [ObservableProperty] private string _messageText = string.Empty;

    [ObservableProperty] private bool _isSending;

    [ObservableProperty] private bool _isCompact;

    public bool IsListVisible => !IsCompact || !HasConversationSelected;
    public bool IsChatVisible => !IsCompact || HasConversationSelected;
    public bool ShowBackButton => IsCompact && HasConversationSelected;
    public bool CanConfigureBluetooth => _bluetooth is not null;
    public bool IsBluetoothEnabled => _bluetooth?.IsEnabled == true;
    public string BluetoothStatusText => Lang.Get(_bluetoothSettingFailed
        ? "lang.kitopia.bluetooth_setting_failed"
        : _bluetoothStatus switch
        {
            BluetoothDiscoveryStatus.Disabled => "lang.kitopia.bluetooth_discovery_disabled",
            BluetoothDiscoveryStatus.Stopped or BluetoothDiscoveryStatus.Starting => "lang.kitopia.bluetooth_discovery_starting",
            BluetoothDiscoveryStatus.Searching => "lang.kitopia.bluetooth_discovery_searching",
            BluetoothDiscoveryStatus.Unavailable => "lang.kitopia.bluetooth_discovery_unavailable",
            _ => "lang.kitopia.bluetooth_discovery_unsupported"
        });
    public bool IsLegacyCompatibilityEnabled => _legacyCompatibilityEnabled;
    public bool CanConfigureLegacyCompatibility => _settings.CanEnableLegacyDeviceCompatibility;
    public bool CanEnableLegacyDeviceCompatibility => CanConfigureLegacyCompatibility && !_legacyCompatibilityEnabled;
    public bool ShowLegacyCompatibilityRequiredPrompt => CanEnableLegacyDeviceCompatibility && Conversations.Any(item => item.IsLegacyDevice);
    public bool ShowMissingDevicesCompatibilityHint => CanConfigureLegacyCompatibility && !Conversations.Any(item => item.IsLegacyDevice);

    public GridLength ListColumnWidth => !IsCompact
        ? new GridLength(320)
        : HasConversationSelected ? new GridLength(0) : new GridLength(1, GridUnitType.Star);

    public GridLength ChatColumnWidth => !IsCompact
        ? new GridLength(1, GridUnitType.Star)
        : HasConversationSelected ? new GridLength(1, GridUnitType.Star) : new GridLength(0);

    partial void OnIsCompactChanged(bool value) {
        OnPropertyChanged(nameof(IsListVisible));
        OnPropertyChanged(nameof(IsChatVisible));
        OnPropertyChanged(nameof(ShowBackButton));
        OnPropertyChanged(nameof(ListColumnWidth));
        OnPropertyChanged(nameof(ChatColumnWidth));
    }

    [RelayCommand]
    private async Task ToggleBluetoothDiscoveryAsync()
    {
        if (_bluetooth is null) return;

        _bluetoothSettingFailed = false;
        var enabled = !_bluetooth.IsEnabled;
        try
        {
            await _bluetooth.SetEnabledAsync(enabled);
        }
        catch (Exception error)
        {
            _bluetoothSettingFailed = _bluetooth.IsEnabled != enabled || !enabled;
            Logger.Warning(error, "Could not apply the Bluetooth nearby discovery setting.");
        }
        finally
        {
            if (!_disposed)
            {
                _bluetoothStatus = _bluetooth.Status;
                OnPropertyChanged(nameof(IsBluetoothEnabled));
                OnPropertyChanged(nameof(BluetoothStatusText));
            }
        }
    }

    [RelayCommand]
    private void BackToList() {
        SelectedConversation = null;
    }

    [RelayCommand]
    private async Task EditCustomNameAsync(DeviceConversationItem? item) {
        if (item?.Device is not { } device || string.IsNullOrWhiteSpace(device.Id)) {
            return;
        }

        var name = await _platform.PromptTextAsync(Lang.Get("lang.kitopia.edit_custom_name"), Lang.Get("lang.kitopia.enter_a_new_custom_name"), device.CustomName);
        if (name is null || !ReferenceEquals(item.Device, device)) {
            return;
        }

        name = name.Trim();
        device.CustomName = name;
        _settings.SetCustomName(device.Id, name);
        item.ApplyDevice(device);
    }

    [RelayCommand]
    private void ClearCustomName(DeviceConversationItem? item) {
        if (item?.Device is not { } device || string.IsNullOrWhiteSpace(device.Id)) {
            return;
        }

        device.CustomName = string.Empty;
        _settings.RemoveCustomName(device.Id);
        item.ApplyDevice(device);
    }

    private void ApplyItemCommands(DeviceChatMessageItem item)
    {
        item.CopyImageCommand = CopyImageCommand;
    }

    private void ApplyItemCommands(FileChatMessageItem item)
    {
        item.AcceptCommand = AcceptIncomingOfferCommand;
        item.RejectCommand = RejectIncomingOfferCommand;
        item.OpenCommand = OpenFileCommand;
        item.SaveAsCommand = SaveAsFileCommand;
        item.CopyFileCommand = CopyFileCommand;
        item.CancelCommand = CancelTransferCommand;
        item.ViewDetailsCommand = ViewFileDetailsCommand;
    }

    private static Bitmap? CreateBitmap(byte[]? pngBytes)
    {
        if (pngBytes is not { Length: > 0 })
        {
            return null;
        }

        try
        {
            using var stream = new MemoryStream(pngBytes, writable: false);
            return new Bitmap(stream);
        }
        catch
        {
            return null;
        }
    }

    private async Task LoadFileIconAsync(FileChatMessageItem item, string path)
    {
        try
        {
            var iconPng = await Task.Run(() => _attachmentStore.GetFileIconPng(path));
            var icon = CreateBitmap(iconPng);
            if (icon is not null)
            {
                ExecuteOnUiThread(() => item.FileIcon = icon);
            }
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "Load file icon failed. Path={Path}", path);
        }
    }

    [RelayCommand(CanExecute = nameof(CanSendMessage))]
    private async Task SendMessageAsync() {
        var conversation = SelectedConversation;
        var text = MessageText.Trim();
        if (conversation is null || string.IsNullOrWhiteSpace(text)) {
            return;
        }

        var message = new DeviceChatMessageItem(text, isOutgoing: true, DateTimeOffset.Now) {
            IsPending = true
        };

        ApplyItemCommands(message);
        conversation.Messages.Add(message);
        conversation.SetLastMessage(text, message.Timestamp);
        conversation.UnreadCount = 0;
        MessageText = string.Empty;
        SortConversations();
        RequestMessageListAutoScroll();

        IsSending = true;
        try {
            await SendToConversationAsync(conversation, text);
            message.IsPending = false;
            message.IsFailed = false;
        }
        catch (Exception ex) {
            message.IsPending = false;
            message.IsFailed = true;
            DeviceCommunicationDiagnostics.Error(nameof(DeviceCommunicationPageViewModel),
                $"Send chat message failed. DeviceId={conversation.DeviceId}", ex);
            _ = _notificationSink.ShowAsync(Lang.Get("lang.kitopia.device_chat"),
                Lang.Format("lang.kitopia.message_send_failed_value", GetSendFailureMessage(ex)), ChatNotificationKind.Error);
        }
        finally {
            IsSending = false;
        }
    }

    private bool CanSendMessage() {
        return CanOperateConversation() && !string.IsNullOrWhiteSpace(MessageText);
    }

    [RelayCommand(CanExecute = nameof(CanEnableLegacyCompatibility))]
    private void EnableLegacyCompatibility()
    {
        _settings.EnableLegacyCompatibility();
        SyncDisplayContext();
    }

    private bool CanEnableLegacyCompatibility() => CanEnableLegacyDeviceCompatibility;

    private string GetSendFailureMessage(Exception exception)
    {
        for (Exception? cause = exception; cause is not null; cause = cause.InnerException)
        {
            switch (cause)
            {
                case AuthenticationException:
                    return Lang.Get("lang.kitopia.chat_send_authentication_failed");
                case TimeoutException or OperationCanceledException:
                case SocketException { SocketErrorCode: SocketError.TimedOut }:
                    return Lang.Get("lang.kitopia.chat_send_timed_out");
                case SocketException { SocketErrorCode: SocketError.ConnectionRefused }:
                    return Lang.Get("lang.kitopia.chat_send_device_unavailable");
                case SocketException { SocketErrorCode: SocketError.NetworkDown or SocketError.NetworkUnreachable or SocketError.HostDown or SocketError.HostUnreachable }:
                    return Lang.Get("lang.kitopia.chat_send_network_unavailable");
            }
        }

        if (exception is IOException || exception.GetBaseException() is SocketException)
        {
            var message = Lang.Get("lang.kitopia.chat_send_connection_closed");
            return _settings.EnableLegacyDeviceCompatibility
                ? message
                : message + " " + Lang.Get("lang.kitopia.chat_send_legacy_compatibility_hint");
        }

        return Lang.Get("lang.kitopia.chat_send_failed_retry");
    }

    private bool CanOperateConversation() {
        return !IsSending && SelectedConversation is { IsOnline: true };
    }

    private async Task SendToConversationAsync(DeviceConversationItem conversation, string text) {
        await _messageAppService.SendTextChatAsync(
            conversation.DeviceId,
            text,
            transportPreference: conversation.ChatTransportPreference);
    }

    private async Task SendImageToConversationAsync(DeviceConversationItem conversation, ImageChatMessage message,
        Stream stream) {
        await _messageAppService.SendImageChatAsync(conversation.DeviceId, message, stream);
    }

    private async Task SendFileToConversationAsync(DeviceConversationItem conversation, FileChatMessage message,
        Stream stream, CancellationToken cancellationToken = default) {
        await _messageAppService.SendFileChatAsync(conversation.DeviceId, message, stream, cancellationToken);
    }

    private async Task RunReceiveLoopAsync(CancellationToken token) {
        try {
            await foreach (var evt in _messageAppService.ReceiveAsync(token)) {
                if (string.IsNullOrWhiteSpace(evt.ConversationId)) continue;
                switch (evt) {
                    case ChatMessageReceivedEvent { Message: TextChatMessage chatMessage }:
                        OnChatMessageReceived(evt.ConversationId, chatMessage.Text, evt.TimestampUtc);
                        break;
                    case ChatMessageReceivedEvent { Message: ImageChatMessage imageMessage } chatEvent:
                        OnImageMessageReceived(evt.ConversationId, imageMessage, chatEvent.PayloadBytes, evt.TimestampUtc);
                        break;
                    case FileTransferUpdatedEvent { Status: FileTransferStatus.WaitingForAccept } transferEvent:
                        OnFileOfferReceived(transferEvent);
                        break;
                    case FileTransferUpdatedEvent transferEvent:
                        OnFileTransferUpdated(transferEvent);
                        break;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) {
            Logger.Warning(ex, "Message receive loop failed.");
        }
    }

    [RelayCommand(CanExecute = nameof(CanOperateConversation))]
    private async Task PasteSendAsync() {
        var conversation = SelectedConversation;
        if (conversation is null) {
            return;
        }

        var errors = new List<string>();

        if (_clipboardService is null) {
            var clipText = await _platform.PromptTextAsync(Lang.Get("lang.kitopia.paste_and_send"), Lang.Get("lang.kitopia.enter_text_to_send"), null);
            if (!string.IsNullOrWhiteSpace(clipText)) {
                MessageText = clipText;
                await SendMessageAsync();
            }
            return;
        }

        var clipboard = await _clipboardService.ReadAsync();

        var text = clipboard.Text?.Trim();
        if (!string.IsNullOrWhiteSpace(text)) {
            if (!string.IsNullOrWhiteSpace(text)) {
                var textMessage = new DeviceChatMessageItem(text, isOutgoing: true, DateTimeOffset.Now) {
                    IsPending = true
                };
                ApplyItemCommands(textMessage);
                conversation.Messages.Add(textMessage);
                conversation.SetLastMessage(text, textMessage.Timestamp);
                conversation.UnreadCount = 0;
                SortConversations();
                RequestMessageListAutoScroll();

                try {
                    await SendToConversationAsync(conversation, text);
                    textMessage.IsPending = false;
                    textMessage.IsFailed = false;
                }
                catch (Exception ex) {
                    textMessage.IsPending = false;
                    textMessage.IsFailed = true;
                    DeviceCommunicationDiagnostics.Error(nameof(DeviceCommunicationPageViewModel),
                        $"Send clipboard text failed. DeviceId={conversation.DeviceId}", ex);
                    errors.Add(GetSendFailureMessage(ex));
                }
            }
        }

        if (clipboard.ImagePng is { Length: > 0 } && !conversation.HasLocalNetworkEndpoint)
            errors.Add(Lang.Get("lang.kitopia.bluetooth_files_require_wlan"));

        if (clipboard.ImagePng is { Length: > 0 } imageBytes && conversation.HasLocalNetworkEndpoint) {
            try {
                    var imageBubble =
                        DeviceChatMessageItem.CreateImage(imageBytes, isOutgoing: true, DateTimeOffset.Now);
                    ApplyItemCommands(imageBubble);
                    imageBubble.IsPending = true;
                    conversation.Messages.Add(imageBubble);
                    conversation.SetLastMessage(Lang.Get("lang.kitopia.image_message"), imageBubble.Timestamp);
                    SortConversations();
                    RequestMessageListAutoScroll();

                    await using var imageStream = new MemoryStream(imageBytes, writable: false);
                    var imageMessage = new ImageChatMessage(conversation.DeviceId, Guid.NewGuid(),
                        imageBytes.LongLength,
                        "image/png", false);
                    try {
                        await SendImageToConversationAsync(conversation, imageMessage, imageStream);
                        imageBubble.IsPending = false;
                        imageBubble.IsFailed = false;
                    }
                    catch {
                        imageBubble.IsPending = false;
                        imageBubble.IsFailed = true;
                        throw;
                    }
            }
            catch (Exception ex) {
                DeviceCommunicationDiagnostics.Error(nameof(DeviceCommunicationPageViewModel),
                    $"Send clipboard image failed. DeviceId={conversation.DeviceId}", ex);
                errors.Add(GetSendFailureMessage(ex));
            }
        }

        if (clipboard.Files.Count > 0) {
            if (conversation.HasLocalNetworkEndpoint)
                QueueFilesForSending(conversation, clipboard.Files, errors);
            else errors.Add(Lang.Get("lang.kitopia.bluetooth_files_require_wlan"));
        }

        if (errors.Count > 0) {
            _ = _notificationSink.ShowAsync(Lang.Get("lang.kitopia.device_chat"), Lang.Format("lang.kitopia.some_listeners_or_senders_failed_value", string.Join(Environment.NewLine, errors.Distinct())),
                ChatNotificationKind.Warning);
        }
    }

    [RelayCommand(CanExecute = nameof(CanSendFiles))]
    private async Task SendFileAsync() {
        var conversation = SelectedConversation;
        if (conversation is null) {
            return;
        }

        var filePaths = await _attachmentStore.PickFilesToSendAsync();
        SendFiles(filePaths);
    }

    public bool CanSendFiles => !IsSending && SelectedConversation is { IsOnline: true, HasLocalNetworkEndpoint: true };

    public void SendFiles(IReadOnlyCollection<string> filePaths) {
        ArgumentNullException.ThrowIfNull(filePaths);

        var conversation = SelectedConversation;
        if (conversation is null || !CanSendFiles || filePaths.Count == 0) {
            return;
        }

        QueueFilesForSending(conversation, filePaths, []);
    }

    private void QueueFilesForSending(DeviceConversationItem conversation, IReadOnlyCollection<string> filePaths,
        List<string> errors) {
        foreach (var filePath in filePaths) {
            if (!File.Exists(filePath)) continue;

            var fileInfo = new FileInfo(filePath);
            var transferId = Guid.NewGuid();

            var fileMessage = new FileChatMessage(
                conversation.DeviceId,
                transferId,
                fileInfo.Name,
                fileInfo.Length);
            var fileBubble = new FileChatMessageItem(fileInfo.Name, fileInfo.Length, isOutgoing: true,
                DateTimeOffset.Now)
            {
                ConversationId = conversation.DeviceId,
                TrackingTransferId = transferId,
                LocalFilePath = filePath
            };
            ApplyItemCommands(fileBubble);
            conversation.Messages.Add(fileBubble);

            conversation.SetLastMessage(Lang.Format("lang.kitopia.file_value", fileInfo.Name), fileBubble.Timestamp);

            var cts = new CancellationTokenSource();
            lock (_fileSendCancellations) { _fileSendCancellations[transferId] = cts; }

            var capturedPath = filePath;
            var capturedBubble = fileBubble;
            var capturedConversation = conversation;
            var capturedToken = cts.Token;
            _ = Task.Run(async () =>
            {
                try
                {
                    var iconPng = _attachmentStore.GetFileIconPng(capturedPath);
                    var icon = CreateBitmap(iconPng);
                    if (icon is not null)
                    {
                        ExecuteOnUiThread(() => capturedBubble.FileIcon = icon);
                    }
                    var msgWithIcon = new FileChatMessage(
                        capturedConversation.DeviceId,
                        transferId,
                        fileInfo.Name,
                        fileInfo.Length,
                        iconPng);
                    await using (var fs = File.OpenRead(capturedPath))
                    {
                        await SendFileToConversationAsync(capturedConversation, msgWithIcon, fs, capturedToken);
                    }
                    ExecuteOnUiThread(() =>
                    {
                        if (!capturedBubble.IsTransferActive) return;
                        capturedBubble.Status = FileTransferStatus.Completed;
                        capturedBubble.ReceiveProgress = 1d;
                    });
                }
                catch (Exception ex)
                {
                    if (capturedToken.IsCancellationRequested) return;
                    ExecuteOnUiThread(() =>
                    {
                        if (capturedBubble.IsTransferActive) capturedBubble.Status = FileTransferStatus.Failed;
                    });
                    lock (errors)
                    {
                        errors.Add($"file:{Path.GetFileName(capturedPath)}:{ex.Message}");
                    }
                }
                finally
                {
                    lock (_fileSendCancellations) { _fileSendCancellations.Remove(transferId); }
                    cts.Dispose();
                }
            });
        }

        SortConversations();
        RequestMessageListAutoScroll();
    }

    private bool CanAcceptIncomingOffer(FileChatMessageItem? item) =>
        item is { CanHandleIncomingOffer: true } && TryGetConversation(item.ConversationId, out var conversation) &&
        conversation.HasLocalNetworkEndpoint;

    [RelayCommand(CanExecute = nameof(CanAcceptIncomingOffer))]
    private async Task AcceptIncomingOfferAsync(FileChatMessageItem? messageItem) {
        if (messageItem is not { CanHandleIncomingOffer: true, TrackingTransferId: { } transferId } offer) {
            return;
        }

        if (!TryGetConversation(offer.ConversationId, out var conversation) || !conversation.HasLocalNetworkEndpoint) {
            return;
        }

        try {
            var saveTarget = await _attachmentStore.PickSaveTargetAsync(offer.FileName);
            if (saveTarget is null) {
                return;
            }

            if (!CanAcceptIncomingOffer(offer)) return;
            offer.Status = FileTransferStatus.Accepted;
            offer.ReceiveProgress = 0d;
            offer.LocalFilePath = saveTarget.LocalPath;
            await _messageAppService.AcceptFileAsync(
                conversation.DeviceId,
                transferId,
                saveTarget.DisplayPath,
                saveTarget.OpenWriteAsync);
            conversation.SetLastMessage(Lang.Format("lang.kitopia.file_value", offer.FileName) + " " + offer.StateText, DateTimeOffset.Now);
            SortConversations();
        }
        catch (Exception ex) {
            if (offer.Status == FileTransferStatus.Accepted) offer.Status = FileTransferStatus.Failed;
            _ = _notificationSink.ShowAsync(Lang.Get("lang.kitopia.device_chat"), Lang.Format("lang.kitopia.failed_to_accept_value", ex.Message), ChatNotificationKind.Error);
        }
    }

    [RelayCommand]
    private async Task RejectIncomingOfferAsync(FileChatMessageItem? messageItem) {
        if (messageItem is not { CanHandleIncomingOffer: true, TrackingTransferId: { } transferId } offer) {
            return;
        }

        var conversation = Conversations.FirstOrDefault(c => c.DeviceId == offer.ConversationId);
        if (conversation is null) {
            return;
        }

        try {
            offer.Status = FileTransferStatus.Rejected;
            await _messageAppService.RejectFileAsync(conversation.DeviceId, transferId, "rejected_by_user");
            conversation.SetLastMessage(Lang.Format("lang.kitopia.file_value", offer.FileName) + " " + offer.StateText, DateTimeOffset.Now);
            SortConversations();
        }
        catch (Exception ex) {
            _ = _notificationSink.ShowAsync(Lang.Get("lang.kitopia.device_chat"), Lang.Format("lang.kitopia.failed_to_reject_value", ex.Message), ChatNotificationKind.Error);
        }
    }

    internal bool HasClipboardService => _clipboardService is not null;

    internal async Task<bool> CopyTextAsync(string? text)
    {
        if (string.IsNullOrEmpty(text) || _clipboardService is null)
        {
            return false;
        }

        try
        {
            return await _clipboardService.SetTextAsync(text);
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Copy text to clipboard failed.");
            return false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanCopyImage))]
    private async Task CopyImageAsync(DeviceChatMessageItem? messageItem) {
        if (messageItem?.ImageBytes is not { Length: > 0 } imageBytes) {
            return;
        }

        try {
            if (_clipboardService is null) {
                _ = _notificationSink.ShowAsync(Lang.Get("lang.kitopia.device_chat"), Lang.Get("lang.kitopia.copying_images_is_unavailable_on_this_platform"), ChatNotificationKind.Warning);
                return;
            }

            var copied = await _clipboardService.SetImageAsync(imageBytes);
            _ = _notificationSink.ShowAsync(Lang.Get("lang.kitopia.device_chat"), copied ? Lang.Get("lang.kitopia.image_copied_to_clipboard") : Lang.Get("lang.kitopia.failed_to_copy_image"),
                copied ? ChatNotificationKind.Information : ChatNotificationKind.Warning);
        }
        catch (Exception ex) {
            Logger.Warning(ex, "Copy image to clipboard failed.");
            _ = _notificationSink.ShowAsync(Lang.Get("lang.kitopia.device_chat"), Lang.Format("lang.kitopia.failed_to_copy_image_value", ex.Message), ChatNotificationKind.Warning);
        }
    }

    private static bool CanCopyImage(DeviceChatMessageItem? messageItem) {
        return messageItem?.ImageBytes is { Length: > 0 };
    }

    [RelayCommand]
    private void OpenFile(FileChatMessageItem? item)
    {
        if (item?.CanUseLocalFile != true || !_platform.CanOpenFile) return;
        try { _platform.OpenFile(item.LocalFilePath!); }
        catch (Exception ex) { Logger.Error(ex, "打开文件失败"); }
    }

    [RelayCommand]
    private async Task SaveAsFileAsync(FileChatMessageItem? item)
    {
        if (item?.CanUseLocalFile != true) return;
        var saveTarget = await _attachmentStore.PickSaveTargetAsync(item.FileName);
        if (saveTarget is null) return;
        await using var src = File.OpenRead(item.LocalFilePath!);
        await using var dst = await saveTarget.OpenWriteAsync(CancellationToken.None);
        if (dst.CanSeek)
        {
            dst.SetLength(0);
        }

        await src.CopyToAsync(dst);
    }

    [RelayCommand]
    private async Task CopyFileAsync(FileChatMessageItem? item)
    {
        if (item?.CanUseLocalFile != true) return;
        if (_clipboardService is null)
        {
            _ = _notificationSink.ShowAsync(Lang.Get("lang.kitopia.device_chat"), Lang.Get("lang.kitopia.copying_file_paths_is_unavailable_on_this_platform"), ChatNotificationKind.Warning);
            return;
        }

        try
        {
            if (!await _clipboardService.SetTextAsync(item.LocalFilePath!))
            {
                _ = _notificationSink.ShowAsync(Lang.Get("lang.kitopia.device_chat"), Lang.Get("lang.kitopia.failed_to_copy_file_path"), ChatNotificationKind.Warning);
            }
        }
        catch (Exception ex) { Logger.Error(ex, "复制文件失败"); }
    }

    [RelayCommand]
    private async Task CancelTransferAsync(FileChatMessageItem? item)
    {
        if (item is not { IsTransferActive: true, TrackingTransferId: { } transferId }) return;
        item.Status = FileTransferStatus.Cancelled;
        lock (_fileSendCancellations)
        {
            if (_fileSendCancellations.TryGetValue(transferId, out var cts))
            {
                cts.Cancel();
            }
        }

        var deviceId = item.ConversationId;
        if (!string.IsNullOrWhiteSpace(deviceId))
        {
            if (TryGetConversation(deviceId, out var conversation))
            {
                conversation.SetLastMessage(Lang.Format("lang.kitopia.file_value", item.FileName) + " " + item.StateText, DateTimeOffset.Now);
                SortConversations();
            }
            try
            {
                await _messageAppService.CancelTransferAsync(deviceId, transferId, "user_cancelled");
            }
            catch (Exception ex)
            {
                Logger.Warning(ex, "Notify peer of transfer cancellation failed. DeviceId={DeviceId} TransferId={TransferId}", deviceId, transferId);
            }
        }
    }

    [RelayCommand]
    private void ViewFileDetails(FileChatMessageItem? item)
    {
        if (item is null) return;
        var details = Lang.Format("lang.kitopia.file_value_size_value_path_value_state_value", item.FileName, item.FileSizeText, item.LocalFilePath ?? Lang.Get("lang.kitopia.none"), item.StateText);
        _ = _notificationSink.ShowAsync(Lang.Get("lang.kitopia.file_details"), details, persistent: true);
    }

    private void ExecuteOnUiThread(Action action) {
        if (_disposed) {
            return;
        }

        _postToUi(() => {
            if (_disposed) {
                return;
            }

            action();
        });
    }

    private static void PostToAvaloniaUiThread(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
            return;
        }

        Dispatcher.UIThread.Post(action);
    }

    public void RefreshCurrentConversationView() {
        if (_disposed) {
            return;
        }

        SyncDisplayContext();
        OnPropertyChanged(nameof(CurrentMessages));
        OnPropertyChanged(nameof(CurrentConversationTitle));
        OnPropertyChanged(nameof(CurrentConversationSubtitle));
        OnPropertyChanged(nameof(HasConversationSelected));
        OnPropertyChanged(nameof(ShowConversationPlaceholder));
        MessageViewRefreshVersion++;
        MessageListVersion++;
    }

    private bool TryGetConversation(
        string conversationId,
        [NotNullWhen(true)] out DeviceConversationItem? conversation) {
        if (!_conversationLookup.TryGetValue(conversationId, out conversation)) {
            conversation = Conversations.FirstOrDefault(c => c.DeviceId == conversationId);
        }

        return conversation is not null;
    }

    private static FileChatMessageItem? FindFileItemByTransferId(DeviceConversationItem conversation, Guid transferId)
    {
        return conversation.Messages.OfType<FileChatMessageItem>()
            .FirstOrDefault(item => item.TrackingTransferId == transferId);
    }

    private void OnDiscoveredDevicesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) {
        if (_disposed) {
            return;
        }

        ExecuteOnUiThread(SyncConversationsFromDiscovery);
    }

    private void OnTrackedDevicePropertyChanged(object? sender, PropertyChangedEventArgs e) {
        if (_disposed || sender is not DiscoveredDevice device) {
            return;
        }

        ExecuteOnUiThread(() => {
            if (!_trackedDevices.TryGetValue(device.Id, out var current) || !ReferenceEquals(current, device)) return;
            _conversationLookup[device.Id].ApplyDevice(device);
            OnPropertyChanged(nameof(ShowLegacyCompatibilityRequiredPrompt));
            OnPropertyChanged(nameof(ShowMissingDevicesCompatibilityHint));
            OnPropertyChanged(nameof(CurrentConversationTitle));
            OnPropertyChanged(nameof(CurrentConversationSubtitle));
            OnPropertyChanged(nameof(CanChooseChatTransport));
            OnPropertyChanged(nameof(CanSendFiles));
            SendFileCommand.NotifyCanExecuteChanged();
            AcceptIncomingOfferCommand.NotifyCanExecuteChanged();
            SortConversations();
        });
    }

    private void OnChatMessageReceived(string conversationId, string message, DateTimeOffset timestampUtc) {
        if (string.IsNullOrWhiteSpace(message)) return;

        ExecuteOnUiThread(() => {
            var conversation = GetOrCreateConversation(conversationId);
            var text = message.Trim();
            var timestamp = timestampUtc.ToLocalTime();
            var incomingText = new DeviceChatMessageItem(text, isOutgoing: false, timestamp);
            ApplyItemCommands(incomingText);
            conversation.Messages.Add(incomingText);
            conversation.SetLastMessage(text, timestamp);

            if (!IsForegroundCurrentConversation(conversation)) {
                conversation.UnreadCount++;
                ShowIncomingNotification(conversation, text);
            }
            else {
                conversation.UnreadCount = 0;
            }

            SortConversations();
            RequestMessageListAutoScroll();
        });
    }

    private void OnImageMessageReceived(string conversationId, ImageChatMessage message, byte[]? payloadBytes, DateTimeOffset timestampUtc) {
        ExecuteOnUiThread(() => {
            var conversation = GetOrCreateConversation(conversationId);
            var timestamp = timestampUtc.ToLocalTime();
            var imageItem = DeviceChatMessageItem.CreateImage(payloadBytes, isOutgoing: false, timestamp);
            if (imageItem.ImagePreview is null) {
                imageItem.Text = Lang.Format("lang.kitopia.image_value", FileChatMessageItem.FormatFileSizeLabel(message.SizeBytes));
            }

            ApplyItemCommands(imageItem);
            conversation.Messages.Add(imageItem);
            conversation.SetLastMessage(Lang.Get("lang.kitopia.image_message"), timestamp);

            if (!IsForegroundCurrentConversation(conversation)) {
                conversation.UnreadCount++;
                ShowIncomingNotification(conversation, Lang.Get("lang.kitopia.image_message"));
            }
            else {
                conversation.UnreadCount = 0;
            }

            SortConversations();
            RequestMessageListAutoScroll();
        });
    }

    private void OnFileOfferReceived(FileTransferUpdatedEvent message) {
        if (_disposed) return;

        ExecuteOnUiThread(() => {
            var conversation = GetOrCreateConversation(message.ConversationId);
            if (FindFileItemByTransferId(conversation, message.TransferId) is not null) return;

            var fileBubble = new FileChatMessageItem(
                message.FileName ?? Lang.Get("lang.kitopia.unknown_file"),
                message.TotalBytes ?? 0,
                isOutgoing: false,
                message.TimestampUtc.ToLocalTime())
            {
                ConversationId = message.ConversationId,
                TrackingTransferId = message.TransferId
            };

            fileBubble.FileIcon = CreateBitmap(message.IconPng);

            if (fileBubble.FileIcon is null)
            {
                var ext = !string.IsNullOrWhiteSpace(message.FileName)
                    ? Path.GetExtension(message.FileName)
                    : null;
                if (ext is not null)
                {
                    _ = LoadFileIconAsync(fileBubble, $"file{ext}");
                }
            }

            ApplyItemCommands(fileBubble);
            conversation.Messages.Add(fileBubble);
            conversation.SetLastMessage(Lang.Format("lang.kitopia.file_value", message.FileName), fileBubble.Timestamp);
            if (!IsForegroundCurrentConversation(conversation))
            {
                conversation.UnreadCount++;
                ShowIncomingNotification(conversation, Lang.Format("lang.kitopia.file_value", fileBubble.FileName));
            }
            else
            {
                conversation.UnreadCount = 0;
            }

            SortConversations();
            RequestMessageListAutoScroll();
        });
    }

    private void OnFileTransferUpdated(FileTransferUpdatedEvent message) {
        if (_disposed) return;
        ExecuteOnUiThread(() => {
            SyncDisplayContext();
            if (!TryGetConversation(message.ConversationId, out var conversation)) return;
            var fileItem = FindFileItemByTransferId(conversation, message.TransferId);
            if (fileItem is null) return;

            // Terminal states must not be undone by events already in flight.
            if (!fileItem.IsTransferActive && fileItem.Status != message.Status &&
                (fileItem.Status != FileTransferStatus.Failed ||
                 message.Status is not (FileTransferStatus.Rejected or FileTransferStatus.Cancelled or FileTransferStatus.Timeout))) return;
            if (message.Status == FileTransferStatus.Delivered && fileItem.IsReceiving) return;
            if (message.Status == FileTransferStatus.Accepted && fileItem.Status == FileTransferStatus.InProgress) return;
            if (message.LocalFilePath is { } localPath) fileItem.LocalFilePath = localPath;

            if (message.Status == FileTransferStatus.InProgress)
            {
                var transferred = Math.Max(0L, message.BytesTransferred ?? 0L);
                var total = Math.Max(1L, message.TotalBytes ?? fileItem.FileSizeBytes);
                fileItem.Status = FileTransferStatus.InProgress;
                if (!fileItem.CanUpdateProgress(message.TimestampUtc)) return;
                fileItem.ReceiveProgress = Math.Clamp((double)transferred / total, 0d, 1d);
                fileItem.UpdateTransferSpeed(transferred, message.TimestampUtc);
            }
            else
            {
                fileItem.Status = message.Status;
                if (message.Status == FileTransferStatus.Completed)
                {
                    fileItem.ReceiveProgress = 1d;
                    if (fileItem.HasLocalFile) _ = LoadFileIconAsync(fileItem, fileItem.LocalFilePath!);
                }
            }

            conversation.SetLastMessage(Lang.Format("lang.kitopia.file_value", fileItem.FileName) + " " + fileItem.StateText,
                message.TimestampUtc.ToLocalTime());
            if (message.Status != FileTransferStatus.InProgress) SortConversations();
            RequestMessageListAutoScroll();
        });
    }

    private void ShowPersistentFileSendErrorToast(string text) {
        _ = _notificationSink.ShowAsync(Lang.Get("lang.kitopia.device_chat"), text, ChatNotificationKind.Error, persistent: true);
    }

    private void ShowIncomingNotification(DeviceConversationItem conversation, string preview)
    {
        if (_notificationSink.IncomingMessagesHandledExternally)
        {
            return;
        }

        _ = _notificationSink.ShowAsync(conversation.DisplayName, preview);
    }

    private bool IsForegroundCurrentConversation(DeviceConversationItem conversation) {
        SyncDisplayContext();
        var mode = _messageAppService.ResolveIncomingDisplayMode(conversation.DeviceId);
        return mode == IncomingMessageDisplayMode.ShowInCurrentConversation;
    }

    private void RequestMessageListAutoScroll() {
        if (_disposed) {
            return;
        }

        _messageListAutoScrollTimer.Stop();
        _messageListAutoScrollTimer.Start();
    }

    public void SyncDisplayContext() {
        if (_disposed) {
            return;
        }

        var bluetoothStatus = _bluetooth?.Status ?? BluetoothDiscoveryStatus.Unsupported;
        if (_bluetoothStatus != bluetoothStatus)
        {
            _bluetoothStatus = bluetoothStatus;
            OnPropertyChanged(nameof(IsBluetoothEnabled));
            OnPropertyChanged(nameof(BluetoothStatusText));
        }

        var compatibilityEnabled = _settings.EnableLegacyDeviceCompatibility;
        if (_legacyCompatibilityEnabled != compatibilityEnabled)
        {
            _legacyCompatibilityEnabled = compatibilityEnabled;
            OnPropertyChanged(nameof(IsLegacyCompatibilityEnabled));
            OnPropertyChanged(nameof(CanEnableLegacyDeviceCompatibility));
            OnPropertyChanged(nameof(ShowLegacyCompatibilityRequiredPrompt));
            OnPropertyChanged(nameof(ShowMissingDevicesCompatibilityHint));
            EnableLegacyCompatibilityCommand.NotifyCanExecuteChanged();
            foreach (var item in Conversations)
            {
                item.IsLegacyCompatibilityEnabled = compatibilityEnabled;
                item.CanEnableLegacyCompatibility = CanEnableLegacyCompatibility();
            }
        }

        var ctx = _platform.GetDisplayContext(SelectedConversation?.DeviceId);
        if (ctx.IsChatPageOpen &&
            _messageAppService.GetRequestedConversationId() is { Length: > 0 } requestedConversationId &&
            TryGetConversation(requestedConversationId, out var requestedConversation))
        {
            _messageAppService.ClearRequestedConversationId();
            if (!ReferenceEquals(SelectedConversation, requestedConversation))
            {
                SelectedConversation = requestedConversation;
                return; // The selection change synchronizes the display context.
            }
        }

        _messageAppService.UpdateDisplayContext(ctx.IsMainWindowActive, ctx.IsChatPageOpen,
            SelectedConversation?.DeviceId);
        if (ctx.IsMainWindowActive && ctx.IsChatPageOpen && SelectedConversation is { } conversation)
            conversation.UnreadCount = 0;
    }

    private DeviceConversationItem? FindConversationByAddress(IPAddress remoteAddress) {
        var normalized = NormalizeAddress(remoteAddress);
        return Conversations.FirstOrDefault(conversation =>
            NormalizeAddress(conversation.Ipv4Address).Equals(normalized) ||
            NormalizeAddress(conversation.Ipv6Address).Equals(normalized));
    }

    private void SyncConversationsFromDiscovery() {
        var discovered = _deviceDiscoveryService.Devices
            .Where(device => !string.IsNullOrWhiteSpace(device.Id))
            .ToList();

        var discoveredIds = new HashSet<string>(discovered.Select(device => device.Id), StringComparer.Ordinal);

        foreach (var (deviceId, trackedDevice) in _trackedDevices.Where(pair => !discoveredIds.Contains(pair.Key))
                     .ToList()) {
            trackedDevice.PropertyChanged -= OnTrackedDevicePropertyChanged;
            _trackedDevices.Remove(deviceId);
            _conversationLookup[deviceId].DetachDevice();
        }

        foreach (var device in discovered) {
            if (!_trackedDevices.TryAdd(device.Id, device)) {
                if (!ReferenceEquals(_trackedDevices[device.Id], device)) {
                    _trackedDevices[device.Id].PropertyChanged -= OnTrackedDevicePropertyChanged;
                    _trackedDevices[device.Id] = device;
                }
            }

            device.PropertyChanged -= OnTrackedDevicePropertyChanged;
            device.PropertyChanged += OnTrackedDevicePropertyChanged;
            GetOrCreateConversation(device.Id, device);
        }

        if (_autoSelectFirstConversation && SelectedConversation is null && Conversations.Count > 0) {
            SelectedConversation = Conversations[0];
        }

        SyncDisplayContext();

        OnPropertyChanged(nameof(CurrentConversationTitle));
        OnPropertyChanged(nameof(CurrentConversationSubtitle));
        OnPropertyChanged(nameof(CanChooseChatTransport));
        SendMessageCommand.NotifyCanExecuteChanged();
        PasteSendCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(ShowLegacyCompatibilityRequiredPrompt));
        OnPropertyChanged(nameof(ShowMissingDevicesCompatibilityHint));
        OnPropertyChanged(nameof(CanSendFiles));
        SendFileCommand.NotifyCanExecuteChanged();
        AcceptIncomingOfferCommand.NotifyCanExecuteChanged();
        SortConversations();
    }

    private DeviceConversationItem GetOrCreateConversation(string deviceId, DiscoveredDevice? device = null) {
        if (_conversationLookup.TryGetValue(deviceId, out var conversation)) {
            if (device is not null) conversation.ApplyDevice(device);
            return conversation;
        }

        conversation = new DeviceConversationItem(deviceId)
        {
            EnableLegacyCompatibilityCommand = EnableLegacyCompatibilityCommand,
            IsLegacyCompatibilityEnabled = _settings.EnableLegacyDeviceCompatibility,
            CanEnableLegacyCompatibility = CanEnableLegacyCompatibility()
        };
        if (device is not null) {
            conversation.ApplyDevice(device);
        } else {
            // Queued messages can outlive their sender's discovery entry.
            conversation.CustomName = _settings.GetCustomName(deviceId) ?? string.Empty;
            conversation.DisplayName = string.IsNullOrWhiteSpace(conversation.CustomName)
                ? $"{conversation.ComputerName} ({DeviceDiscoverySignature.ComputePublicKeyHash(deviceId)[..8]})"
                : conversation.CustomName;
        }

        _conversationLookup.Add(deviceId, conversation);
        Conversations.Add(conversation);
        OnPropertyChanged(nameof(HasConversations));
        OnPropertyChanged(nameof(HasNoConversations));
        if (device is null && _autoSelectFirstConversation && SelectedConversation is null)
            SelectedConversation = conversation;
        return conversation;
    }

    private void SortConversations() {
        var selectedConversation = SelectedConversation;
        var sorted = Conversations
            .OrderByDescending(conversation => conversation.LastMessageAt ?? DateTimeOffset.MinValue)
            .ThenByDescending(conversation => conversation.IsOnline)
            .ThenBy(conversation => conversation.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        for (var index = 0; index < sorted.Count; index++) {
            var target = sorted[index];
            var current = Conversations.IndexOf(target);
            if (current >= 0 && current != index) {
                Conversations.Move(current, index);
            }
        }

        if (selectedConversation is not null &&
            SelectedConversation is null &&
            Conversations.Contains(selectedConversation)) {
            SelectedConversation = selectedConversation;
        }
    }

    private static IPAddress NormalizeAddress(IPAddress address) {
        return address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
    }

    partial void OnSelectedConversationChanged(DeviceConversationItem? value) {
        SyncDisplayContext();

        OnPropertyChanged(nameof(HasConversationSelected));
        OnPropertyChanged(nameof(IsListVisible));
        OnPropertyChanged(nameof(IsChatVisible));
        OnPropertyChanged(nameof(ShowBackButton));
        OnPropertyChanged(nameof(ListColumnWidth));
        OnPropertyChanged(nameof(ChatColumnWidth));
        OnPropertyChanged(nameof(ShowConversationPlaceholder));
        OnPropertyChanged(nameof(CurrentMessages));
        OnPropertyChanged(nameof(CurrentConversationTitle));
        OnPropertyChanged(nameof(CurrentConversationSubtitle));
        RequestMessageListAutoScroll();
        SendMessageCommand.NotifyCanExecuteChanged();
        PasteSendCommand.NotifyCanExecuteChanged();
        SendFileCommand.NotifyCanExecuteChanged();
    }

    partial void OnMessageTextChanged(string value) {
        SendMessageCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsSendingChanged(bool value) {
        SendMessageCommand.NotifyCanExecuteChanged();
        PasteSendCommand.NotifyCanExecuteChanged();
        SendFileCommand.NotifyCanExecuteChanged();
    }

    public void Dispose() {
        if (_disposed) {
            return;
        }

        _disposed = true;
        _receiveCancellation.Cancel();
        _displayContextSyncTimer.Stop();
        _messageListAutoScrollTimer.Stop();
        _deviceDiscoveryService.Devices.CollectionChanged -= OnDiscoveredDevicesCollectionChanged;
        Lang.Current.PropertyChanged -= OnLanguageChanged;
        foreach (var trackedDevice in _trackedDevices.Values) {
            trackedDevice.PropertyChanged -= OnTrackedDevicePropertyChanged;
        }

        _trackedDevices.Clear();

        lock (_fileSendCancellations)
        {
            foreach (var cts in _fileSendCancellations.Values)
            {
                cts.Cancel();
                cts.Dispose();
            }
            _fileSendCancellations.Clear();
        }

        _receiveCancellation.Dispose();
    }
}

public partial class DeviceConversationItem : ObservableObject {
    internal void RefreshLanguage()
    {
        if (LastMessageAt is null) LastMessagePreview = Lang.Get("lang.kitopia.no_messages");
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(AddressSummaryText));
        OnPropertyChanged(nameof(LegacyDeviceDetails));
    }
    public DeviceConversationItem(string deviceId) {
        DeviceId = deviceId;
    }

    public string DeviceId { get; }
    public ObservableCollection<object> Messages { get; } = [];

    public DiscoveredDevice? Device { get; private set; }

    public IRelayCommand? EnableLegacyCompatibilityCommand { get; init; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLegacyDevice))]
    [NotifyPropertyChangedFor(nameof(LegacyDeviceDetails))]
    private Version? _discoveryProtocolVersion;

    [ObservableProperty] private bool _isLegacyCompatibilityEnabled;
    [ObservableProperty] private bool _canEnableLegacyCompatibility;

    public bool IsLegacyDevice => DiscoveryProtocolVersion is { } version &&
                                  version < DeviceDiscoveryService.CurrentProtocolVersion;

    public string LegacyDeviceDetails => Lang.Format("lang.kitopia.legacy_device_protocol_details",
        DiscoveryProtocolVersion, DeviceDiscoveryService.CurrentProtocolVersion);

    [ObservableProperty] private string _computerName = Lang.Get("lang.kitopia.unknown_device");

    [ObservableProperty] private string _customName = string.Empty;

    [ObservableProperty] private string _operatingSystem = string.Empty;

    [ObservableProperty] private string _displayName = "Unknown Device";

    [ObservableProperty] private IPAddress _ipv4Address = IPAddress.None;

    [ObservableProperty] private IPAddress _ipv6Address = IPAddress.None;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLocalNetworkEndpoint))]
    [NotifyPropertyChangedFor(nameof(ShowLocalNetworkDetails))]
    [NotifyPropertyChangedFor(nameof(AddressSummaryText))]
    private int _tcpPort;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AddressSummaryText))]
    private bool _hasBluetooth;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowLocalNetworkDetails))]
    [NotifyPropertyChangedFor(nameof(AddressSummaryText))]
    private ChatTransportPreference _chatTransportPreference = ChatTransportPreference.Automatic;

    [ObservableProperty] private bool _isOnline;

    [ObservableProperty] private string _lastMessagePreview = Lang.Get("lang.kitopia.no_messages");

    [ObservableProperty] private DateTimeOffset? _lastMessageAt;

    [ObservableProperty] private int _unreadCount;

    public bool HasIpv4 => Ipv4Address != IPAddress.None;
    public bool HasIpv6 => Ipv6Address != IPAddress.None;
    public bool HasLocalNetworkEndpoint => TcpPort is > 0 and <= 65535 && (HasIpv4 || Socket.OSSupportsIPv6 && HasIpv6);
    public bool ShowLocalNetworkDetails => HasLocalNetworkEndpoint && ChatTransportPreference != ChatTransportPreference.Bluetooth;
    public string Ipv4AddressText => HasIpv4 ? Ipv4Address.ToString() : "Unknown IPv4";
    public string Ipv6AddressText => Ipv6Address.ToString();

    public string AddressSummaryText {
        get {
            if (!ShowLocalNetworkDetails) {
                if (HasBluetooth)
                    return Lang.Get("lang.kitopia.bluetooth_text_only");
                return Lang.Get(ChatTransportPreference == ChatTransportPreference.Bluetooth
                    ? "lang.kitopia.chat_transport_bluetooth"
                    : "lang.kitopia.unknown_ip");
            }

            if (HasIpv4 && HasIpv6)
                return $"IPv4: {Ipv4AddressText} | IPv6: {Ipv6AddressText}";

            return HasIpv4 ? $"IPv4: {Ipv4AddressText}" : $"IPv6: {Ipv6AddressText}";
        }
    }

    public bool HasOperatingSystem => !string.IsNullOrWhiteSpace(OperatingSystem);

    public string OperatingSystemTagText => OperatingSystem;

    public IPAddress PreferredTransportAddress => Ipv6Address != IPAddress.None ? Ipv6Address : Ipv4Address;
        public string StatusText => IsOnline ? Lang.Get("lang.kitopia.online") : Lang.Get("lang.kitopia.offline");
    public bool HasUnread => UnreadCount > 0;
    public string UnreadCountText => UnreadCount > 99 ? "99+" : UnreadCount.ToString();
    public string LastMessageTimeText => LastMessageAt?.ToLocalTime().ToString("HH:mm") ?? string.Empty;

    public void ApplyDevice(DiscoveredDevice device) {
        Device = device;
        DisplayName = device.DisplayName;
        ComputerName = device.ComputerName;
        CustomName = device.CustomName;
        OperatingSystem = device.OperatingSystemDisplayName;
        DiscoveryProtocolVersion = device.DiscoveryProtocolVersion;
        Ipv4Address = device.Ipv4Address;
        Ipv6Address = device.Ipv6Address;
        TcpPort = device.TcpPort;
        HasBluetooth = device.HasBluetooth;
        IsOnline = true;
    }

    internal void DetachDevice() {
        Device = null;
        IsOnline = false;
        Ipv4Address = IPAddress.None;
        Ipv6Address = IPAddress.None;
        TcpPort = 0;
        HasBluetooth = false;
        DiscoveryProtocolVersion = null;
    }

    public void SetLastMessage(string message, DateTimeOffset messageTime) {
        LastMessagePreview = BuildPreview(message);
        LastMessageAt = messageTime;
    }

    partial void OnIpv4AddressChanged(IPAddress value) {
        OnPropertyChanged(nameof(HasIpv4));
        OnPropertyChanged(nameof(Ipv4AddressText));
        OnPropertyChanged(nameof(AddressSummaryText));
        OnPropertyChanged(nameof(PreferredTransportAddress));
        OnPropertyChanged(nameof(HasLocalNetworkEndpoint));
        OnPropertyChanged(nameof(ShowLocalNetworkDetails));
    }

    partial void OnIpv6AddressChanged(IPAddress value) {
        OnPropertyChanged(nameof(HasIpv6));
        OnPropertyChanged(nameof(Ipv6AddressText));
        OnPropertyChanged(nameof(AddressSummaryText));
        OnPropertyChanged(nameof(PreferredTransportAddress));
        OnPropertyChanged(nameof(HasLocalNetworkEndpoint));
        OnPropertyChanged(nameof(ShowLocalNetworkDetails));
    }

    partial void OnIsOnlineChanged(bool value) {
        OnPropertyChanged(nameof(StatusText));
    }

    partial void OnOperatingSystemChanged(string value) {
        OnPropertyChanged(nameof(HasOperatingSystem));
        OnPropertyChanged(nameof(OperatingSystemTagText));
    }

    partial void OnUnreadCountChanged(int value) {
        OnPropertyChanged(nameof(HasUnread));
        OnPropertyChanged(nameof(UnreadCountText));
    }

    partial void OnLastMessageAtChanged(DateTimeOffset? value) {
        OnPropertyChanged(nameof(LastMessageTimeText));
    }

    private static string BuildPreview(string message) {
        var singleLine = message.ReplaceLineEndings(" ").Trim();
        if (singleLine.Length <= 36) {
            return singleLine;
        }

        return $"{singleLine[..36]}...";
    }
}

public partial class DeviceChatMessageItem : ObservableObject {
    public DeviceChatMessageItem(string text, bool isOutgoing, DateTimeOffset timestamp) {
        _text = text;
        _isOutgoing = isOutgoing;
        _timestamp = timestamp;
    }

    public static DeviceChatMessageItem CreateImage(byte[]? imageBytes, bool isOutgoing, DateTimeOffset timestamp) {
        var item = new DeviceChatMessageItem(string.Empty, isOutgoing, timestamp);
        if (imageBytes is null || imageBytes.Length == 0) {
            return item;
        }

        item.ImageBytes = imageBytes;

        try {
            using var stream = new MemoryStream(imageBytes, writable: false);
            item.ImagePreview = new Bitmap(stream);
        }
        catch {
            item.ImagePreview = null;
        }

        return item;
    }

    [ObservableProperty] private string _text;
    [ObservableProperty] private bool _isOutgoing;
    [ObservableProperty] private DateTimeOffset _timestamp;
    [ObservableProperty] private bool _isPending;
    [ObservableProperty] private bool _isFailed;
    [ObservableProperty] private Bitmap? _imagePreview;
    [ObservableProperty] private byte[]? _imageBytes;
    [ObservableProperty] private System.Windows.Input.ICommand? _previewImageCommand;
    [ObservableProperty] private System.Windows.Input.ICommand? _copyTextCommand;

    public System.Windows.Input.ICommand? CopyImageCommand { get; set; }

    public bool IsIncoming => !IsOutgoing;
    public bool HasImage => ImagePreview is not null;
    public bool HasText => !string.IsNullOrWhiteSpace(Text);
    public string TimeText => Timestamp.ToLocalTime().ToString("HH:mm");
    public string StateText => IsFailed
        ? Lang.Get("lang.kitopia.failed")
        : IsPending ? Lang.Get("lang.kitopia.sending") : string.Empty;
    public bool HasState => !string.IsNullOrEmpty(StateText);

    internal void RefreshLanguage()
    {
        OnPropertyChanged(nameof(StateText));
        OnPropertyChanged(nameof(HasState));
    }

    partial void OnIsOutgoingChanged(bool value) => OnPropertyChanged(nameof(IsIncoming));
    partial void OnTimestampChanged(DateTimeOffset value) => OnPropertyChanged(nameof(TimeText));
    partial void OnTextChanged(string value) => OnPropertyChanged(nameof(HasText));
    partial void OnImagePreviewChanged(Bitmap? value) => OnPropertyChanged(nameof(HasImage));

    partial void OnIsPendingChanged(bool value)
    {
        OnPropertyChanged(nameof(StateText));
        OnPropertyChanged(nameof(HasState));
    }

    partial void OnIsFailedChanged(bool value)
    {
        OnPropertyChanged(nameof(StateText));
        OnPropertyChanged(nameof(HasState));
    }
}
