using Kitopia.Desktop.Features.Search;
using Kitopia.Desktop.Features.Services;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.SearchWindow.InputData;

namespace Kitopia.Desktop.Features.Search.InputProcessing;

public sealed class PathAnalyzer : IAction
{
    private const string ActionId = "kitopia/search/path";

    public ActionDefinition Definition { get; } = new()
    {
        Id = ActionId,
        Name = "lang.kitopia.open_file",
        Description = "lang.kitopia.open_file",
        Category = "lang.kitopia.search_and_windows",
        IconSymbol = 0xf15b,
        Order = 1,
        Surfaces = ActionSurface.Search
    };

    public IEnumerable<ActionSuggestion> GetSuggestions(ActionContext context)
    {
        var inputs = BuiltInSearchInputs.GetInputs(context);
        if (inputs.Count == 0) yield break;

        var appTool = ServiceManager.Services.GetRequiredService<IAppToolService>();
        foreach (var input in inputs)
        {
            if (input.InputType is not (InputType.文件 or InputType.目录) || input.Data is not string path)
                continue;

            var index = new SearchIndex();
            appTool.IndexItem(index, path);
            var sourceName = input.InputType == InputType.文件
                ? new FileInfo(path).Name
                : new DirectoryInfo(path).Name;
            var displayFormat = input.InputType == InputType.文件
                ? "lang.kitopia.messages.open_file_value"
                : "lang.kitopia.messages.open_folder_value";

            foreach (var (_, entry) in index.GetEntriesSnapshot())
            {
                var values = BuiltInSearchInputs.Bind(context);
                values["path"] = entry.OnlyKey;
                values["searchEntry"] = entry;
                values["fileType"] = entry.FileType;
                values["arguments"] = entry.Arguments;
                values["startDirectory"] = entry.StartDirectory;
                values["launchPath"] = entry.LaunchPath;
                values["iconPath"] = entry.IconPath;
                values["fileSize"] = entry.FileSize;
                values["dateModified"] = entry.DateModified;
                values["isFolder"] = entry.IsFolder;
                yield return new ActionSuggestion(
                    Kitopia.Feature.Localization.Lang.Format(displayFormat, sourceName),
                    values,
                    null,
                    entry.IconSymbol == 0 ? Definition.IconSymbol : entry.IconSymbol,
                    false,
                    entry.OnlyKey);
            }
        }
    }

    public ValueTask ExecuteAsync(ActionContext context, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var searchItem = ServiceManager.Services.GetRequiredService<ISearchItemTool>();
        if (context.GetValue<SearchEntry>("searchEntry") is SearchEntry entry)
        {
            searchItem.OpenFile(entry.ToSearchViewItem());
            return ValueTask.CompletedTask;
        }

        var path = context.GetValue<string>("path");
        if (string.IsNullOrWhiteSpace(path))
            path = BuiltInSearchInputs.GetInputs(context)
                .FirstOrDefault(input => input.InputType is InputType.文件 or InputType.目录)?.Data as string;
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("搜索路径动作缺少路径输入。", nameof(context));

        searchItem.OpenFile(new SearchViewItem
        {
            ItemDisplayName = path,
            OnlyKey = path,
            FileType = Directory.Exists(path) ? FileType.文件夹 : FileType.文件,
            IsVisible = true
        });
        return ValueTask.CompletedTask;
    }
}
