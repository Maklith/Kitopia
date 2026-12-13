using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using KitopiaEx.Ocr;
using KitopiaEx.Translate;
using PluginCore;
using PluginCore.CustomScenario.Attribute.Scenario;

namespace KitopiaEx.CustomScenarioMethods;

[ScenarioMethodCategory("lang.kitopiaex.translate")]
public class Translate
{
    private const string Source = "sourceTranslateLang=lang.kitopiaex.source_language";
    private const string Target = "translateLang=lang.kitopiaex.target_language";
    private const string Translation = "return=lang.kitopiaex.translated_text";

    [ScenarioMethod("lang.kitopiaex.translate_ocr_results", "dResult=lang.kitopiaex.ocr_result_data", Source, Target,
        "return=lang.kitopiaex.translated_regions", Id = "翻译文字提取结果")]
    public async Task<IEnumerable<OcrResult>> TranslateOcrResults(IEnumerable<OcrResult> dResult,
        [SelfInput] SourceTranslateLang sourceTranslateLang = SourceTranslateLang.自动检测,
        [SelfInput] TargetTranslateLang translateLang = TargetTranslateLang.简体中文, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(dResult);
        ct.ThrowIfCancellationRequested();
        var result = new List<OcrResult>();
        foreach (var item in dResult)
        {
            var text = await TranslateApi.GetTranslation(item.Text, sourceTranslateLang, translateLang, ct)
                .ConfigureAwait(false);
            result.Add(item with { Text = text });
        }

        return result;
    }

    [ScenarioMethod("lang.kitopiaex.translate_text", "dResult=lang.kitopiaex.original_text", Source, Target,
        Translation, Id = "翻译文字")]
    public Task<string> TranslateOcrResults(string dResult,
        [SelfInput] SourceTranslateLang sourceTranslateLang = SourceTranslateLang.自动检测,
        [SelfInput] TargetTranslateLang translateLang = TargetTranslateLang.简体中文, CancellationToken? ct = null) =>
        TranslateApi.GetTranslation(dResult, sourceTranslateLang, translateLang, ct ?? CancellationToken.None);

    [ScenarioMethod("lang.kitopiaex.translate_image", "image=lang.kitopiaex.image_data", Source, Target,
        Translation, Id = "translate.image")]
    public async Task<string> TranslateImage(ScreenCaptureResult image,
        [SelfInput] SourceTranslateLang sourceTranslateLang = SourceTranslateLang.自动检测,
        [SelfInput] TargetTranslateLang translateLang = TargetTranslateLang.简体中文, CancellationToken ct = default)
    {
        var text = await Ocr.ExtractTextAsync(image, ct).ConfigureAwait(false);
        return await TranslateApi.GetTranslation(text, sourceTranslateLang, translateLang, ct).ConfigureAwait(false);
    }
}
