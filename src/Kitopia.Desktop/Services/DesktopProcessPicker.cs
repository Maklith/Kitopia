using System;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.ViewModel.Windows;
#if WINDOWS
using Kitopia.Desktop.Platform.Windows.Services;
#endif
using Kitopia.Desktop.Windows;

namespace Kitopia.Desktop.Services;

public sealed class DesktopProcessPicker : IProcessPicker
{
    private static Window? MainWindow =>
        (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;

    public async Task<string?> PickProcessAsync(
        string title,
        object? owner = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        cancellationToken.ThrowIfCancellationRequested();

        var ownerWindow = owner as Window ?? MainWindow;
        if (ownerWindow is not { IsVisible: true }) return null;
#if WINDOWS
        var model = new ProcessPickerWindowViewModel(WindowsProcessSnapshot.Read);
#else
        var model = new ProcessPickerWindowViewModel(ReadProcesses);
#endif
        var picker = new ProcessPickerWindow { Title = title, DataContext = model };
        var result = await picker.ShowDialog<string?>(ownerWindow);
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

#if !WINDOWS
    private static IEnumerable<ProcessPickerNode> ReadProcesses(CancellationToken token)
    {
        var processes = Process.GetProcesses();
        var nodes = new List<ProcessPickerNode>(processes.Length);
        try
        {
            foreach (var process in processes)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var name = process.ProcessName;
                    string? path = null;
                    try { path = process.MainModule?.FileName; }
                    catch (Exception e) when (e is System.ComponentModel.Win32Exception or UnauthorizedAccessException or InvalidOperationException) { }
                    nodes.Add(new ProcessPickerNode(process.Id, -1, name, path ?? string.Empty));
                }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
            return nodes;
        }
        finally
        {
            foreach (var process in processes) process.Dispose();
        }
    }
#endif
}
