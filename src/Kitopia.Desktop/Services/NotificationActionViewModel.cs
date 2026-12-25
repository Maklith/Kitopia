using System;
using CommunityToolkit.Mvvm.Input;

namespace Kitopia.Desktop.Services;

internal sealed class NotificationActionViewModel(string label, bool isPrimary, Action execute)
{
    public string Label { get; } = label;

    public bool IsPrimary { get; } = isPrimary;

    public IRelayCommand Command { get; } = new RelayCommand(execute);
}
