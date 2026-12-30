using PluginCore.SearchWindow.InputData;
using PluginCore.SearchWindow.InputDataAnalyzer;

namespace Kitopia.Desktop.Features.Search.InputProcessing;

public class UrlIdentifier : IInputDataIdentifier
{
    public IEnumerable<InputData> IdentifyInputData(InputDataAnalyzeTimeFlags analyzeTimeFlags, string? s)
    {
        if (UrlAnalyzer.TryNormalizeHttpUrl(s, out var url))
        {
            yield return new InputData
            {
                InputType = InputType.网址,
                Data = url
            };
        }
    }
}
