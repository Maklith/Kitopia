using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Kitopia.Feature.Localization;

public sealed class Lang : ObservableObject
{
    public const string DefaultLanguage = "zh-CN";
    // Capture the user's UI language before application language overrides change it.
    private static readonly CultureInfo _systemCulture = CultureInfo.CurrentUICulture;
    private readonly Dictionary<string, Dictionary<string, Dictionary<string, string>>> _sources = new(StringComparer.Ordinal);
    private Dictionary<string, string> _fallback = new(StringComparer.Ordinal);
    private Dictionary<string, string> _translations = new(StringComparer.Ordinal);

    public static Lang Current { get; } = new();

    public IReadOnlyList<string> Languages => _sources.Values.SelectMany(source => source.Keys)
        .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToArray();

    public string Language { get; private set; } = string.Empty;
    public CultureInfo Culture { get; private set; } = CultureInfo.GetCultureInfo(DefaultLanguage);
    public IEnumerable<string> Keys => ReferenceEquals(_fallback, _translations)
        ? _fallback.Keys : _fallback.Keys.Union(_translations.Keys);
    public string this[string key] => _translations.TryGetValue(key, out var value)
        ? value : _fallback.GetValueOrDefault(key, key);

    public Lang()
    {
        RegisterAssembly(typeof(Lang).Assembly);
        UseLanguage(null);
    }

    public static string Get(string key) => Current[key];

    public static string Get(Enum value) => Get(value.GetType().GetField(value.ToString())
        ?.GetCustomAttribute<DescriptionAttribute>()?.Description ?? value.ToString());

    public static string Format(string key, params object?[] args) =>
        string.Format(Current.Culture, Current[key], args);

    public void UseLanguage(string? language)
    {
        var culture = string.IsNullOrWhiteSpace(language) ? _systemCulture : GetCulture(language);
        var selected = Languages.FirstOrDefault(code => string.Equals(code, culture.Name, StringComparison.OrdinalIgnoreCase))
            ?? Languages.FirstOrDefault(code => GetCulture(code).TwoLetterISOLanguageName == culture.TwoLetterISOLanguageName)
            ?? DefaultLanguage;
        if (Language == selected)
            return;

        Language = selected;
        Culture = CultureInfo.GetCultureInfo(selected);
        CultureInfo.CurrentUICulture = Culture;
        CultureInfo.DefaultThreadCurrentUICulture = Culture;
        RefreshTranslations();
        OnPropertyChanged(nameof(Language));
    }

    public void RegisterAssembly(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        var name = assembly.GetName().Name!;
        var prefix = name + ".lang.";
        var dictionaries = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var resource in assembly.GetManifestResourceNames()
                     .Where(resource => resource.StartsWith(prefix, StringComparison.Ordinal) && resource.EndsWith(".json", StringComparison.Ordinal)))
        {
            var language = resource[prefix.Length..^5];
            _ = CultureInfo.GetCultureInfo(language);
            using var stream = assembly.GetManifestResourceStream(resource)!;
            var dictionary = JsonSerializer.Deserialize(stream, LangJsonContext.Default.DictionaryStringString)
                ?? throw new InvalidOperationException($"Invalid language dictionary: {resource}.");
            var keyPrefix = name == typeof(Lang).Assembly.GetName().Name ? "lang.kitopia." : "lang." + name.ToLowerInvariant() + ".";
            if (keyPrefix == "lang.kitopia." && assembly != typeof(Lang).Assembly)
                throw new InvalidOperationException("The lang.kitopia namespace is reserved for the client.");
            foreach (var key in dictionary.Keys)
                if (!key.StartsWith(keyPrefix, StringComparison.Ordinal) || key.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '.' or '_')))
                    throw new InvalidOperationException($"Language key '{key}' must use the namespace '{keyPrefix}'.");
            dictionaries.Add(language, dictionary);
        }
        if (dictionaries.Count == 0) return;
        if (!dictionaries.TryGetValue(DefaultLanguage, out var fallback))
            throw new InvalidOperationException($"Assembly '{name}' needs a {DefaultLanguage} fallback dictionary.");

        // Assigning an existing dictionary entry replaces only its value, not its key.
        // Reinsert shared keys using this assembly's fallback strings, never the global intern pool.
        foreach (var translation in dictionaries.Values)
        {
            if (ReferenceEquals(translation, fallback)) continue;
            foreach (var (key, value) in fallback)
                if (translation.Remove(key, out var translated))
                    translation.Add(key, translated == value ? value : translated);
        }
        // Retain strings only, so localization cannot keep a collectible plugin assembly alive.
        _sources[name] = dictionaries;
        RefreshTranslations();
        OnPropertyChanged(nameof(Languages));
    }

    public void UnregisterAssembly(string assemblyName)
    {
        if (assemblyName == typeof(Lang).Assembly.GetName().Name || !_sources.Remove(assemblyName)) return;
        RefreshTranslations();
        OnPropertyChanged(nameof(Languages));
    }

    private void RefreshTranslations()
    {
        var fallback = MergeTranslations(DefaultLanguage);
        var translations = Language.Length == 0 || string.Equals(Language, DefaultLanguage, StringComparison.OrdinalIgnoreCase)
            ? fallback : MergeTranslations(Language);
        _fallback = fallback;
        _translations = translations;
        OnPropertyChanged(nameof(Keys));
        OnPropertyChanged("Item");
        OnPropertyChanged("Item[]");
    }

    private Dictionary<string, string> MergeTranslations(string language)
    {
        // Registered dictionaries are immutable after publication; only multiple sources need a merge.
        if (_sources.Count == 1 && _sources.Values.First().TryGetValue(language, out var single)) return single;

        var merged = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var source in _sources.Values)
        {
            var selected = source.GetValueOrDefault(language)
                ?? source.FirstOrDefault(pair => GetCulture(pair.Key).TwoLetterISOLanguageName == Culture.TwoLetterISOLanguageName).Value;
            if (selected is not null)
                foreach (var entry in selected) merged.Add(entry.Key, entry.Value);
        }
        return merged;
    }

    private static CultureInfo GetCulture(string language)
    {
        try { return CultureInfo.GetCultureInfo(language); }
        catch (CultureNotFoundException) { return CultureInfo.GetCultureInfo(DefaultLanguage); }
    }

}

[JsonSerializable(typeof(Dictionary<string, string>))]
internal partial class LangJsonContext : JsonSerializerContext;
