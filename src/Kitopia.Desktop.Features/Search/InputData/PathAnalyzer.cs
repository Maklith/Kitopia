using Kitopia.Desktop.Features.Services;
using Kitopia.Feature.Localization;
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
        foreach (var input in BuiltInSearchInputs.GetInputs(context))
        {
            if (input is not PathIdentifier.PathInput target || target.Data is not string path) continue;

            var isFolder = target.InputType == InputType.目录;
            var format = isFolder ? "lang.kitopia.messages.open_folder_value" : "lang.kitopia.messages.open_file_value";
            var entry = new SearchEntry
            {
                DisplayName = target.Name,
                OnlyKey = path,
                StartDirectory = isFolder ? null : Path.GetDirectoryName(path),
                FileType = isFolder ? FileType.文件夹 : FileType.文件,
                IsFolder = isFolder
            };
            var values = BuiltInSearchInputs.Bind(context);
            values["path"] = path;
            values["searchEntry"] = entry;
            yield return new ActionSuggestion(Lang.Format(format, target.Name), values,
                IconSymbol: 0, ShowAsMiniApp: false, OnlyKey: path, FileType: entry.FileType);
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
