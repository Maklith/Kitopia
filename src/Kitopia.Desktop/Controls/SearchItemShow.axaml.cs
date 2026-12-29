using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using Kitopia.Desktop.Features.Indexing;
using Kitopia.Desktop.Features.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;

namespace Kitopia.Desktop.Controls;

public class SearchItemShow : Button
{
    public static readonly StyledProperty<SearchViewItem?> SearchViewItemProperty =
        AvaloniaProperty.Register<SearchItemShow, SearchViewItem?>(nameof(SearchViewItem));

    public static readonly StyledProperty<bool> IsSelectedProperty =
        AvaloniaProperty.Register<SearchItemShow, bool>(nameof(IsSelected));


    public static readonly StyledProperty<string?> OnlyKeyProperty =
        AvaloniaProperty.Register<SearchItemShow, string?>(nameof(OnlyKey), "");


    [Bindable(true)]
    [Category("SearchViewItem")]
    public SearchViewItem? SearchViewItem
    {
        get => GetValue(SearchViewItemProperty);
        set => SetValue(SearchViewItemProperty, value);
    }

    [Bindable(true)]
    [Category("IsSelected")]
    public bool IsSelected
    {
        get => GetValue(IsSelectedProperty);
        set => SetValue(IsSelectedProperty, value);
    }

    [Bindable(true)]
    [Category("OnlyKey")]
    public string? OnlyKey
    {
        get => GetValue(OnlyKeyProperty);
        set => SetValue(OnlyKeyProperty, value);
    }

    public SearchItemShow()
    {
        Command = new RelayCommand(Choose);
    }

    static SearchItemShow()
    {
        OnlyKeyProperty.Changed.AddClassHandler<SearchItemShow>(OnOnlyKeyChanged);
    }

    private void Choose()
    {
        ServiceManager.RequiredServices.GetRequiredService<ISearchItemChooseService>().Choose(item =>
        {
            if (item is not null)
                Dispatcher.UIThread.Post(() => OnlyKey = item.OnlyKey);
        });
    }

    private static void OnOnlyKeyChanged(SearchItemShow searchItemShow, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.NewValue is string value &&
            ServiceManager.RequiredServices.GetRequiredService<IIndexService>().TryGetValue(value, out var searchEntry))
        {
            searchItemShow.SearchViewItem = searchEntry.ToSearchViewItem();
            searchItemShow.IsSelected = true;
        }
        else
        {
            searchItemShow.SearchViewItem = null;
            searchItemShow.IsSelected = false;
        }
    }
}
