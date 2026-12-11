using System;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.Search.ViewModels;
using Kitopia.Desktop.Windows;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;

namespace Kitopia.Desktop.Services;

public class SearchItemChooseService(IServiceProvider services) : ISearchItemChooseService
{
    public void Choose(Action<SearchViewItem> action)
    {
        services.GetRequiredService<SearchWindowViewModel>().SetSelectMode(true, action);
        var searchWindow = services.GetRequiredService<SearchWindow>();
        searchWindow.Show();

        searchWindow.Focus();
        searchWindow.tx.Focus();
    }
}
