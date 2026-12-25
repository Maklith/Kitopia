using System.Collections.ObjectModel;
using System.Collections.Specialized;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Kitopia.Feature.Localization;
using Kitopia.Feature.DeviceCommunication.Application;
using Kitopia.Feature.DeviceCommunication.Discovery;
using Kitopia.Feature.DeviceCommunication.Messages.Chat;
using ObservableCollections;
using PluginCore.Notifications;

namespace Kitopia.Desktop.Features.ViewModel.Windows;

public partial class LanFileShareWindowViewModel : ObservableObject, IDisposable
{
    private readonly IDeviceDiscoveryService _deviceDiscoveryService;
    private readonly IMessageAppService _messageAppService;
    private readonly INotificationService _notifications;

    public NotifyCollectionChangedSynchronizedViewList<DiscoveredDevice> DiscoveredDevices => _deviceDiscoveryService.Devices;
    public ObservableCollection<ShareFileItem> SelectedFiles { get; } = new();

    [ObservableProperty]
    private bool _isSending;

    public bool HasFiles => SelectedFiles.Count > 0;
    public bool HasDevices => DiscoveredDevices.Count > 0;
    public bool CanSend => HasFiles && !IsSending;
    public string FilesHeader => HasFiles ? Lang.Format("lang.kitopia.files_to_send_value", SelectedFiles.Count) : Lang.Get("lang.kitopia.files_to_send");
    public string DevicesHeader => HasDevices ? Lang.Format("lang.kitopia.online_devices_value", DiscoveredDevices.Count) : Lang.Get("lang.kitopia.online_devices");

    public LanFileShareWindowViewModel(
        IDeviceDiscoveryService deviceDiscoveryService,
        IMessageAppService messageAppService,
        INotificationService notifications)
    {
        _deviceDiscoveryService = deviceDiscoveryService;
        _messageAppService = messageAppService;
        _notifications = notifications;

        SelectedFiles.CollectionChanged += OnSelectedFilesCollectionChanged;
        DiscoveredDevices.CollectionChanged += OnDiscoveredDevicesCollectionChanged;
    }

    public void Dispose()
    {
        SelectedFiles.CollectionChanged -= OnSelectedFilesCollectionChanged;
        DiscoveredDevices.CollectionChanged -= OnDiscoveredDevicesCollectionChanged;
    }

    public void SetSelectedFiles(IEnumerable<string> filePaths)
    {
        SelectedFiles.Clear();

        var uniquePaths = filePaths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Trim().Trim('"'))
            .Distinct(StringComparer.OrdinalIgnoreCase);

        foreach (var path in uniquePaths)
        {
            if (!File.Exists(path))
            {
                continue;
            }

            var info = new FileInfo(path);
            SelectedFiles.Add(new ShareFileItem(info.Name, info.FullName, FormatFileSize(info.Length)));
        }
    }

    [RelayCommand]
    private void RemoveFile(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        var item = SelectedFiles.FirstOrDefault(
            f => string.Equals(f.FilePath, filePath, StringComparison.OrdinalIgnoreCase));
        if (item != null)
        {
            SelectedFiles.Remove(item);
        }
    }

    [RelayCommand]
    private void ClearFiles()
    {
        SelectedFiles.Clear();
    }

    [RelayCommand]
    private async Task SendToDevice(DiscoveredDevice? device)
    {
        if (device is null || !CanSend)
        {
            return;
        }

        var filesToSend = SelectedFiles.Select(f => f.FilePath).ToList();
        if (filesToSend.Count == 0)
        {
            _ = _notifications.NotifyAsync(Lang.Get("lang.kitopia.lan_sharing"), Lang.Get("lang.kitopia.no_files_available_to_send"), NotificationSeverity.Warning);
            return;
        }

        IsSending = true;
        var targetName = string.IsNullOrWhiteSpace(device.DisplayName) ? device.ToString() : device.DisplayName;

        try
        {
            foreach (var filePath in filesToSend)
            {
                var fileInfo = new FileInfo(filePath);
                await using var fileStream = fileInfo.OpenRead();
                var transferId = Guid.NewGuid();
                var fileMessage = new FileChatMessage(device.Id, transferId, fileInfo.Name, fileInfo.Length);
                await SendFileToDeviceAsync(device, fileMessage, fileStream);
            }

            _ = _notifications.NotifyAsync(
                Lang.Get("lang.kitopia.lan_sharing"),
                Lang.Format("lang.kitopia.requested_value_file_transfers_to_value", targetName, filesToSend.Count),
                NotificationSeverity.Success);
        }
        catch (Exception ex)
        {
            _ = _notifications.NotifyAsync(
                Lang.Get("lang.kitopia.lan_sharing_failed"),
                Lang.Format("lang.kitopia.failed_to_send_to_value_value", targetName, ex.Message),
                NotificationSeverity.Error);
        }
        finally
        {
            IsSending = false;
        }
    }

    private async Task SendFileToDeviceAsync(DiscoveredDevice device, FileChatMessage message, Stream stream)
    {
        if (string.IsNullOrWhiteSpace(device.Id))
        {
            throw new InvalidOperationException("Invalid target device identity.");
        }

        await _messageAppService.SendFileChatAsync(device.Id, message, stream);
    }

    private void OnSelectedFilesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(HasFiles));
        OnPropertyChanged(nameof(CanSend));
        OnPropertyChanged(nameof(FilesHeader));
    }

    private void OnDiscoveredDevicesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(HasDevices));
        OnPropertyChanged(nameof(DevicesHeader));
    }

    partial void OnIsSendingChanged(bool value)
    {
        OnPropertyChanged(nameof(CanSend));
    }

    private static string FormatFileSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024d:F1} KB";
        if (bytes < 1024 * 1024 * 1024) return $"{bytes / 1024d / 1024d:F1} MB";
        return $"{bytes / 1024d / 1024d / 1024d:F1} GB";
    }
}

public sealed class ShareFileItem
{
    public string FileName { get; }
    public string FilePath { get; }
    public string FileSizeText { get; }

    public ShareFileItem(string fileName, string filePath, string fileSizeText)
    {
        FileName = fileName;
        FilePath = filePath;
        FileSizeText = fileSizeText;
    }
}
