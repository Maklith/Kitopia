using System;
using System.Collections.Generic;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.ViewModel.Windows;
using Kitopia.Feature.DeviceCommunication.Application;
using Kitopia.Feature.DeviceCommunication.Discovery;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.Notifications;

namespace Kitopia.Desktop.Windows;

public partial class LanFileShareWindow : Window, ILanFileShareWindow
{
    public LanFileShareWindow()
    {
        InitializeComponent();
    }

    private void InitializeComponent()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public void Show(IReadOnlyCollection<string> filePaths)
    {
        if (DataContext is not LanFileShareWindowViewModel vm)
        {
            var deviceDiscoveryService = ServiceManager.Services.GetService<IDeviceDiscoveryService>();
            var messageAppService = ServiceManager.Services.GetService<IMessageAppService>();
            var notifications = ServiceManager.Services.GetService<INotificationService>();
            if (deviceDiscoveryService is null || messageAppService is null || notifications is null)
            {
                return;
            }

            vm = new LanFileShareWindowViewModel(deviceDiscoveryService, messageAppService, notifications);
            DataContext = vm;
        }

        vm.SetSelectedFiles(filePaths);
        base.Show();
        Activate();
    }

    protected override void OnClosed(EventArgs e)
    {
        if (DataContext is IDisposable disposable)
        {
            disposable.Dispose();
        }

        base.OnClosed(e);
    }
}
