using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;

namespace KitopiaEx.Translate;

public static class TranslateApi
{
    private static BingTranslationService _fallback = new();

    public static string TargetTranslateLangToName(TargetTranslateLang lang) =>
        BingTranslationService.GetTargetLanguage(ToTargetLanguage(lang));

    public static string SourceTranslateLangToName(SourceTranslateLang lang) =>
        BingTranslationService.GetSourceLanguage(ToSourceLanguage(lang));

    public static async Task<string> GetTranslation(string text, SourceTranslateLang from, TargetTranslateLang to,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(text)) return text;

        var service = Kitopia.ServiceProvider?.GetService<ITranslationService>() ?? _fallback;
        return await service.TranslateAsync(text, ToSourceLanguage(from), ToTargetLanguage(to), cancellationToken)
            .ConfigureAwait(false);
    }

    private static TranslationSourceLanguage ToSourceLanguage(SourceTranslateLang language) => language switch
    {
        SourceTranslateLang.自动检测 => TranslationSourceLanguage.Auto,
        SourceTranslateLang.简体中文 => TranslationSourceLanguage.SimplifiedChinese,
        SourceTranslateLang.繁體中文 => TranslationSourceLanguage.TraditionalChinese,
        SourceTranslateLang.English => TranslationSourceLanguage.English,
        SourceTranslateLang.日本語 => TranslationSourceLanguage.Japanese,
        _ => throw new ArgumentOutOfRangeException(nameof(language), language, null)
    };

    private static TranslationTargetLanguage ToTargetLanguage(TargetTranslateLang language) => language switch
    {
        TargetTranslateLang.简体中文 => TranslationTargetLanguage.SimplifiedChinese,
        TargetTranslateLang.繁體中文 => TranslationTargetLanguage.TraditionalChinese,
        TargetTranslateLang.English => TranslationTargetLanguage.English,
        TargetTranslateLang.日本語 => TranslationTargetLanguage.Japanese,
        _ => throw new ArgumentOutOfRangeException(nameof(language), language, null)
    };
}
