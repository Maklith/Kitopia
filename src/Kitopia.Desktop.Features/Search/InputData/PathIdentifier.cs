using Kitopia.Desktop.Features.Services;
using PluginCore.SearchWindow.InputData;
using PluginCore.SearchWindow.InputDataAnalyzer;
using Serilog;
using SearchWindowViewModel = Kitopia.Desktop.Features.Search.ViewModels.SearchWindowViewModel;

namespace Kitopia.Desktop.Features.Search.InputProcessing;

public class PathIdentifier : IInputDataIdentifier
{
    private static ILogger Logger = LogManager.Logger.ForContext<SearchWindowViewModel>();

    // Keep typed targets distinct from pasted attachments without changing the SDK's string payload.
    internal sealed class PathInput : InputData
    {
        public PathInput(FileSystemInfo target)
        {
            InputType = target is DirectoryInfo ? InputType.目录 : InputType.文件;
            Data = target.FullName;
            Name = target.Name;
        }

        public string Name { get; }
    }

    public IEnumerable<InputData> IdentifyInputData(InputDataAnalyzeTimeFlags analyzeTimeFlags, string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) yield break;
        text = text.Trim().Trim('"');
        if (!Path.IsPathRooted(text)) yield break;
        if (File.Exists(text))
        {
            var fileInfo = new FileInfo(text);
            Logger.Debug($"检测路径{fileInfo.FullName}");
            yield return new PathInput(fileInfo);
            if (fileInfo.Directory is { } directory) yield return new PathInput(directory);
        }
        else if (Directory.Exists(text))
        {
            var directoryInfo = new DirectoryInfo(text);
            Logger.Debug($"检测路径{directoryInfo.FullName}");
            yield return new PathInput(directoryInfo);
        }
    }
}
