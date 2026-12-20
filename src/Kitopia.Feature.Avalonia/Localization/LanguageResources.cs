using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.Utilities;
using Kitopia.Feature.Localization;

namespace Kitopia.Feature.Avalonia.Localization;

public sealed class LanguageResources : ResourceDictionary, IWeakEventSubscriber<PropertyChangedEventArgs>
{
    public LanguageResources()
    {
        UpdateResources();
        WeakEvents.ThreadSafePropertyChanged.Subscribe(Lang.Current, this);
    }

    void IWeakEventSubscriber<PropertyChangedEventArgs>.OnEvent(object? sender, WeakEvent ev, PropertyChangedEventArgs args)
    {
        // A replacement application can run on the same UI thread with a different dispatcher.
        if (args.PropertyName == nameof(Lang.Keys) && Dispatcher == Dispatcher.UIThread && CheckAccess())
            UpdateResources();
    }

    private void UpdateResources()
    {
        // SetItems raises one resource notification after all translations have been updated.
        var keys = Lang.Current.Keys.ToHashSet(StringComparer.Ordinal);
        SetItems(keys.Select(key => new KeyValuePair<object, object?>(key, Lang.Get(key)))
            .Concat(Keys.OfType<string>().Where(key => !keys.Contains(key))
                .Select(key => new KeyValuePair<object, object?>(key, null))));
    }
}
