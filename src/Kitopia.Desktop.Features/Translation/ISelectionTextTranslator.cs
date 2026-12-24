using PluginCore;

namespace Kitopia.Desktop.Features.Translation;

public interface ISelectionTextTranslator
{
    Task<string> TranslateSelectionAsync(
        string text,
        TranslationSourceLanguage sourceLanguage = TranslationSourceLanguage.Auto,
        TranslationTargetLanguage targetLanguage = TranslationTargetLanguage.SimplifiedChinese,
        CancellationToken cancellationToken = default);

    Task<string> TranslateSelectionAsync(
        string text,
        TranslationSourceLanguage sourceLanguage,
        TranslationTargetLanguage targetLanguage,
        Action<string>? onPartialTranslation,
        CancellationToken cancellationToken = default)
        => TranslateSelectionAsync(text, sourceLanguage, targetLanguage, cancellationToken);
}
