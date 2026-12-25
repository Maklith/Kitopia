#region

using System.Collections.ObjectModel;
using System.Reactive.Linq;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Kitopia.Feature.Localization;
using Kitopia.Desktop.Features.Services;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.Services.Plugin;
using Kitopia.Desktop.Features.Search.InputProcessing;
using Kitopia.Desktop.Features.Search.ProcessUsage;
using Kitopia.Desktop.Features.Indexing;
using Microsoft.Extensions.DependencyInjection;
using ObservableCollections;
using OpenCvSharp;
using PluginCore;
using PluginCore.SearchWindow.InputData;
using PluginCore.SearchWindow.InputDataAnalyzer;
using ReactiveUI;
using Serilog;

#endregion

namespace Kitopia.Desktop.Features.Search.ViewModels;

/// <summary>
/// 文件类型过滤器 / File type filter for search results
/// </summary>
public class FileTypeFilter
{
    /// <summary>获取或设置文件类型 / Gets or sets the file type</summary>
    public FileType FileType { get; set; }

    /// <summary>获取或设置是否选中 / Gets or sets whether the filter is checked</summary>
    public bool IsChecked { get; set; }
}

/// <summary>
/// 搜索窗口视图模型 / Search window view model for handling search functionality
/// </summary>
public partial class SearchWindowViewModel : ObservableRecipient, ISearchFeatureService
{
    private static readonly ILogger Logger = LogManager.Logger.ForContext<SearchWindowViewModel>();
    private IIndexService Index => ServiceManager.Services.GetRequiredService<IIndexService>();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEverythingUnavailable))]
    [NotifyPropertyChangedFor(nameof(IsEverythingConnected))]
    [NotifyPropertyChangedFor(nameof(IsEverythingStatusPending))]
    [NotifyPropertyChangedFor(nameof(ShowEverythingStatus))]
    private bool? _isEverythingAvailable;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEverythingUnavailable))]
    [NotifyPropertyChangedFor(nameof(IsEverythingConnected))]
    [NotifyPropertyChangedFor(nameof(IsEverythingStatusPending))]
    [NotifyPropertyChangedFor(nameof(ShowEverythingStatus))]
    [NotifyCanExecuteChangedFor(nameof(CheckEverythingAvailabilityCommand))]
    private bool _isCheckingEverything;
    public bool IsEverythingUnavailable => !IsCheckingEverything && IsEverythingAvailable is false;
    public bool IsEverythingConnected => !IsCheckingEverything && IsEverythingAvailable is true;
    public bool IsEverythingStatusPending => IsCheckingEverything || IsEverythingAvailable is null;
    public bool ShowEverythingStatus => IsEverythingMode || IsCheckingEverything || IsEverythingAvailable is false;
    private CancellationTokenSource? _everythingAvailabilityCancellation;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEverythingStatus))]
    private bool _isEverythingMode;
    [ObservableProperty] private EverythingSortOrder _everythingSortOrder = EverythingSortOrder.NameAscending;
    private string _everythingQuery = string.Empty;
    private int _everythingOffset;
    private bool _everythingHasMore;
    private bool _isEverythingLoading;


    [ObservableProperty] private ObservableCollection<FileTypeFilter> _fileTypes = new();

    [ObservableProperty] private ObservableCollection<InputData> _inputDatas = new();
    [ObservableProperty] private ObservableCollection<InputData> _pastedInputs = new();
    private readonly List<List<InputData>> _pastedInputBatches = [];
    [ObservableProperty] private ObservableList<SearchViewItem> _items = new(100);
    [ObservableProperty] private ObservableCollection<SearchViewItem> _pinnedItems = new();
    [ObservableProperty] private ISynchronizedView<SearchViewItem, SearchViewItem> _itemsView;
    [ObservableProperty] private NotifyCollectionChangedSynchronizedViewList<SearchViewItem> _itemsViewList;
    [ObservableProperty] private SearchViewItem? _selectedItem;
    [ObservableProperty] private SearchViewItem? _selectedPinnedItem;
    [ObservableProperty] private bool _isPreviewMode;
    [ObservableProperty] private bool _canUsePreview;
    [ObservableProperty] private bool _isSemanticSearching;
    [ObservableProperty] private bool _isSemanticSearchPending;
    [ObservableProperty] private bool? _previewModeOverride;
    public MouseQuickWindowViewModel FilePreview { get; } = new();
    private SearchViewItem? _lastClickedPreviewItem;


    [ObservableProperty] private bool _nowInSelectMode;

    private bool _reloading;
    private int _loadLastRequestId;
    private int _loadLastAppliedId;
    private int _loadLastScheduled;
    private int _searchVersion;
    private CancellationTokenSource? _searchCancellation;
    internal Task ActiveSearchTask { get; private set; } = Task.CompletedTask;
    private readonly Dictionary<string, SearchResultContext> _resultContexts = new(StringComparer.Ordinal);


    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsVerticalEmptySearch))]
    private string _search=string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDirectorySearch))]
    [NotifyPropertyChangedFor(nameof(IsVerticalEmptySearch))]
    private string? _directorySearchPath;
    public bool IsDirectorySearch => !string.IsNullOrEmpty(DirectorySearchPath);
    public bool IsVerticalEmptySearch => ConfigManger.Config.verticalEmptySearchResults
                                         && string.IsNullOrEmpty(Search) && !IsDirectorySearch;
    private Action<SearchViewItem?>? _selectAction;


    [ObservableProperty] private int? _selectedIndex = -1;

    [ObservableProperty] private bool _showFileTypeFilter;
    [ObservableProperty] private bool _showPinnedItems;
    [ObservableProperty] private bool _showInputData;

    private static void RunOnUiThread(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
            return;
        }

        Dispatcher.UIThread.Post(action);
    }

    public SearchWindowViewModel()
    {
        BuiltInSearchInputs.EnsureRegistered();
        ItemsView = Items.CreateView(e => e);
        ItemsViewList = ItemsView.ToNotifyCollectionChanged();
        this.WhenAnyValue(e => e.Search)
            .DistinctUntilChanged()
            .Subscribe(ToSearch, e => { Logger.Error(e, ""); });
    }

    partial void OnEverythingSortOrderChanged(EverythingSortOrder value)
    {
        if (IsEverythingMode)
        {
            ToSearch(Search);
        }
    }

    private bool CanCheckEverythingAvailability => !IsCheckingEverything && !_isEverythingLoading;

    public void CancelEverythingAvailabilityCheck()
    {
        var cancellation = _everythingAvailabilityCancellation;
        _everythingAvailabilityCancellation = null;
        cancellation?.Cancel();
        IsCheckingEverything = false;
    }

    [RelayCommand(CanExecute = nameof(CanCheckEverythingAvailability))]
    public async Task CheckEverythingAvailabilityAsync()
    {
        if (!CanCheckEverythingAvailability) return;
        var service = ServiceManager.Services.GetService<IEverythingAvailabilityService>();
        if (service is null)
        {
            if (IsEverythingMode) IsEverythingAvailable = false;
            return;
        }

        using var cancellation = new CancellationTokenSource();
        _everythingAvailabilityCancellation = cancellation;
        IsCheckingEverything = true;
        try
        {
            var available = await Task.Run(() => service.IsAvailable(cancellation.Token), cancellation.Token);
            if (ReferenceEquals(_everythingAvailabilityCancellation, cancellation) && !cancellation.IsCancellationRequested)
            {
                IsEverythingAvailable = available;
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            Logger.Warning(exception, "Everything availability check failed");
            if (ReferenceEquals(_everythingAvailabilityCancellation, cancellation)) IsEverythingAvailable = false;
        }
        finally
        {
            if (ReferenceEquals(_everythingAvailabilityCancellation, cancellation))
            {
                _everythingAvailabilityCancellation = null;
                IsCheckingEverything = false;
            }
        }
    }

    partial void OnSelectedPinnedItemChanged(SearchViewItem? value)
    {
        if (value is not null)
            SelectedItem = null;
    }

    partial void OnSelectedItemChanged(SearchViewItem? value)
    {
        if (value is not null) SelectedPinnedItem = null;
        _lastClickedPreviewItem = null;
        UpdatePreview(value);
    }

    partial void OnNowInSelectModeChanged(bool value)
    {
        if (value)
        {
            PreviewModeOverride = null;
        }

        UpdateDisplayMode();
    }

    [RelayCommand]
    private void TogglePreviewMode()
    {
        if (!CanUsePreview)
        {
            return;
        }

        PreviewModeOverride = !IsPreviewMode;
        UpdateDisplayMode();
    }

    public void ClosePreviewMode()
    {
        PreviewModeOverride = false;
        UpdateDisplayMode();
    }


    private readonly Dictionary<object, List<string>> _analyzerIndexedKeys = new();

    public void AddPluginItems(IEnumerable<SearchViewItem> items)
    {
        foreach (var item in items)
        {
            Index.TryAdd(ToSearchEntry(item), IndexSource.Plugin);
        }

        Index.RebuildPinyinSearcher();
    }

    public void RemovePluginItems(IEnumerable<SearchViewItem> items)
    {
        foreach (var item in items)
        {
            Index.TryRemove(item.OnlyKey);
            RunOnUiThread(() =>
            {
                var indexedItem = Items.FirstOrDefault(candidate => candidate.OnlyKey == item.OnlyKey);
                if (indexedItem is not null)
                {
                    Items.Remove(indexedItem);
                }

                var pinnedItem = PinnedItems.FirstOrDefault(candidate => candidate.OnlyKey == item.OnlyKey);
                if (pinnedItem is not null)
                {
                    PinnedItems.Remove(pinnedItem);
                }
                UpdateSelection();
            });
        }

        Index.RebuildPinyinSearcher();
    }

    private static SearchEntry ToSearchEntry(SearchViewItem item)
    {
        return new SearchEntry
        {
            DisplayName = item.ItemDisplayName,
            OnlyKey = item.OnlyKey,
            FileType = item.FileType,
            IconSymbol = item.IconSymbol,
            Arguments = item.Arguments,
            LaunchPath = item.LaunchPath,
            IconPath = item.IconPath,
            StartDirectory = item.StartDirectory
        };
    }
    
    public void RemoveAnalyzerIndex(object analyzer)
    {
        if (_analyzerIndexedKeys.TryGetValue(analyzer, out var keys))
        {
            foreach (var key in keys)
            {
                if (Index.TryRemove(key))
                {
                    Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        var svItem = Items.FirstOrDefault(e => e.OnlyKey == key);
                        if (svItem is not null) Items.Remove(svItem);
                        svItem = PinnedItems.FirstOrDefault(e => e.OnlyKey == key);
                        if (svItem is not null) PinnedItems.Remove(svItem);
                        UpdateSelection();
                    });
                }
            }
            _analyzerIndexedKeys.Remove(analyzer);
            Index.RebuildPinyinSearcher();
        }
    }
    
    public void UpdateIndexOnWindowOpen() =>
        ServiceManager.Services.GetRequiredService<IIndexMaintenanceService>().RefreshWindowOpenEntries();


    public void LoadLastImmediately()
    {
        var requestId = Interlocked.Increment(ref _loadLastRequestId);
        Volatile.Write(ref _loadLastAppliedId, requestId);
        LoadLastCore();
    }

    public void LoadLast()
    {
        Interlocked.Increment(ref _loadLastRequestId);

        if (Interlocked.Exchange(ref _loadLastScheduled, 1) == 1)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                while (Volatile.Read(ref _loadLastAppliedId) != Volatile.Read(ref _loadLastRequestId))
                {
                    Volatile.Write(ref _loadLastAppliedId, Volatile.Read(ref _loadLastRequestId));
                    LoadLastCore();
                }
            }
            finally
            {
                Volatile.Write(ref _loadLastScheduled, 0);

                if (Volatile.Read(ref _loadLastAppliedId) != Volatile.Read(ref _loadLastRequestId))
                {
                    LoadLast();
                }
            }
        });
    }

    private void LoadLastCore()
    {
        if (!string.IsNullOrEmpty(Search) || IsDirectorySearch) return;
        OnPropertyChanged(nameof(IsVerticalEmptySearch));

        Logger.Debug("加载历史记录");

        Items.Clear();
        PinnedItems.Clear();
        _resultContexts.Clear();
        PreviewModeOverride = null;
        IsPreviewMode = false;
        SelectedItem = null;
        SelectedPinnedItem = null;
        IsEverythingMode = false;
        _everythingQuery = string.Empty;
        _everythingOffset = 0;
        _everythingHasMore = false;
        _isEverythingLoading = false;

        var limit = 0;
        var verticalItems = IsVerticalEmptySearch ? new List<SearchViewItem>() : null;
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        if (ConfigManger.Config.alwayShows.Any())
        {
            Logger.Debug("加载常驻");
            foreach (var configAlwayShow in ConfigManger.Config.alwayShows)
                if (Index.TryGetValue(configAlwayShow, out var searchEntry))
                {
                    var item = searchEntry.ToSearchViewItem();
                    Logger.Debug("加载常驻:" + item.OnlyKey);

                    item.IsPined = true;
                    seenKeys.Add(item.OnlyKey);
                    if (verticalItems is not null) verticalItems.Add(item);
                    else PinnedItems.Add(item);

                    limit++;
                }
        }

        if (ConfigManger.Config.lastOpens.Any())
        {
            Logger.Debug("加载历史");
            var sortedDict = ConfigManger.Config.lastOpens
                .Select(p => new
                {
                    p.Key,
                    p.Value,
                    Score = p.Value.AccessTimes.Sum(t => 1.0 / (1.0 + (DateTime.Now - t).TotalDays))
                })
                .Where(p => p.Score > 0)
                .OrderByDescending(p => p.Score)
                .ToDictionary(p => p.Key, p => p.Value);
            foreach (var (key, _) in sortedDict)
            {
                if (limit >= ConfigManger.Config.maxHistory)
                {
                    Logger.Debug("超过历史记录限制,当前" + limit);
                    break;
                }

                if (Index.TryGetValue(key, out var entry))
                {
                    var item = entry.ToSearchViewItem();
                    Logger.Debug("加载历史:" + item.OnlyKey);

                    if (seenKeys.Add(item.OnlyKey))
                    {
                        if (verticalItems is not null) verticalItems.Add(item);
                        else PinnedItems.Add(item);
                        limit++;
                    }
                }
            }
        }

        if (verticalItems is { Count: > 0 })
        {
            Items.AddRange(verticalItems);
        }

        ProcessInputData(null, InputDataAnalyzeTimeFlags.InputEmpty);
        ShowPinnedItems = PinnedItems.Count > 0;
        FileTypes.Clear();
        ItemsView.ResetFilter();
        ShowFileTypeFilter = FileTypes.Count > 0;
        foreach (var searchViewItem in Items)
        {
            searchViewItem.PinyinItem = null;
        }
        UpdateDisplayMode();
    }


    public bool PasteClipboardInput()
    {
        if (IsDirectorySearch) return false;
        var clipboard = ServiceManager.Services.GetService<IClipboardService>();
        if (clipboard is null) return false;

        var inputs = new List<InputData>();
        // Prefer file objects over other clipboard representations of those same files.
        if (clipboard.HasFiles())
        {
            foreach (var path in clipboard.GetFiles().Distinct(
                         OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal))
            {
                if (File.Exists(path)) inputs.Add(new InputData { InputType = InputType.文件, Data = path });
                else if (Directory.Exists(path)) inputs.Add(new InputData { InputType = InputType.目录, Data = path });
            }
        }
        else if (clipboard.HasImage())
        {
            var image = clipboard.GetImage();
            if (image is not null && !image.Empty())
            {
                inputs.Add(new InputData
                {
                    InputType = InputType.图像,
                    Data = image,
                    DisposeAction = input => ((Mat)input.Data).Dispose()
                });
            }
            else image?.Dispose();
        }
        if (inputs.Count == 0) return false;

        _pastedInputBatches.Add(inputs);
        foreach (var input in inputs)
            PastedInputs.Add(input);
        ToSearch(Search);
        return true;
    }

    private void ClearPastedInputsCore()
    {
        _pastedInputBatches.Clear();
        PastedInputs.Clear();
    }

    public void ClearPastedInputs()
    {
        if (PastedInputs.Count == 0) return;
        ClearPastedInputsCore();
        ToSearch(Search);
    }

    public void RemoveLastPastedInputBatch()
    {
        if (_pastedInputBatches.Count == 0) return;

        var batch = _pastedInputBatches[^1];
        _pastedInputBatches.RemoveAt(_pastedInputBatches.Count - 1);
        foreach (var input in batch)
            PastedInputs.Remove(input);
        ToSearch(Search);
    }

    [RelayCommand]
    private void RemoveInput(InputData input)
    {
        if (!PastedInputs.Remove(input))
        {
            Search = string.Empty;
            return;
        }

        for (var i = _pastedInputBatches.Count - 1; i >= 0; i--)
        {
            if (!_pastedInputBatches[i].Remove(input)) continue;
            if (_pastedInputBatches[i].Count == 0) _pastedInputBatches.RemoveAt(i);
            break;
        }
        ToSearch(Search);
    }

    private readonly List<SearchViewItem> _lastSearchItems = new();
    private readonly List<SearchEntry> _lastTransientSearchEntries = new();
    private readonly Dictionary<string, SearchViewItem> _lastTransientSearchItems = new(StringComparer.Ordinal);
    public void ProcessInputData(string? value, InputDataAnalyzeTimeFlags nowTimeFlags) =>
        ProcessInputData(value, nowTimeFlags, deferActionSuggestions: false);

    private void ProcessInputData(
        string? value,
        InputDataAnalyzeTimeFlags nowTimeFlags,
        bool deferActionSuggestions)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => ProcessInputData(value, nowTimeFlags, deferActionSuggestions));
            return;
        }

        foreach (var lastSearchItem in _lastSearchItems)
        {
            PinnedItems.Remove(lastSearchItem);
            Items.Remove(lastSearchItem);
        }
        _lastSearchItems.Clear();
        _lastTransientSearchEntries.Clear();
        _lastTransientSearchItems.Clear();
        List<InputData> inputDatas = new(PastedInputs);

        foreach (var (_, funcs) in PluginOverall.SearchWindowInputDataIdentifies)
        foreach (var func in funcs)
        {
            var inputData = func.Invoke(nowTimeFlags, value);
            inputDatas.AddRange(inputData);
        }

        if (!string.IsNullOrWhiteSpace(value))
            inputDatas.Add(new InputData
            {
                InputType = InputType.文本,
                Data = value
            });

        if (InputDatas.Count == 1
            && InputDatas[0].InputType == InputType.文本
            && inputDatas.Count == 1
            && inputDatas[0].InputType == InputType.文本)
        {
            InputDatas[0].Data = inputDatas[0].Data;
        }
        else
        {
            InputDatas.Clear();
            foreach (var inputData in inputDatas) InputDatas.Add(inputData);
        }
        ShowInputData = InputDatas.Count > 0;
        
        foreach (var (_, funcs) in PluginOverall.SearchWindowInputDataAnalyzers)
        foreach (var func in funcs)
        {
            var inputDataAnalyzeTimeFlags = func.Item1.Invoke();
            if ((inputDataAnalyzeTimeFlags & nowTimeFlags) == 0) continue; // 如果当前时间标志不匹配，则跳过
            var enumerable = func.Item2.Invoke(InputDatas).ToList();
            _lastSearchItems.AddRange(enumerable);
            foreach (var searchViewItem in enumerable)
            {
                if (searchViewItem.ShowAsMiniApp && IsQuickAccessContext(value) && !IsVerticalEmptySearch)
                    PinnedItems.Insert(0, searchViewItem);
                else
                    Items.Insert(0, searchViewItem);
            }
        }

        if (!deferActionSuggestions)
        {
            var actionValues = new Dictionary<string, object?>
            {
                ["inputs"] = InputDatas.ToArray(),
                ["text"] = value
            };
            var actionContext = new ActionContext(ActionOrigin.Search, actionValues, value,
                text => IndexService.MatchesPinyinText(text, value ?? string.Empty));
            var actionRegistry = ServiceManager.Services.GetService<IActionRegistry>();
            if (actionRegistry is not null)
            {
                foreach (var action in actionRegistry.GetActions(ActionSurface.Search))
                foreach (var suggestion in action.GetSuggestions(actionContext))
                {
                    var item = new SearchViewItem
                    {
                        ItemDisplayName = suggestion.DisplayName,
                        FileType = suggestion.FileType,
                        GetIconAction = suggestion.GetIconAction,
                        OnlyKey = suggestion.OnlyKey ?? action.Definition.Id,
                        IconSymbol = suggestion.IconSymbol ?? action.Definition.IconSymbol,
                        IsVisible = true,
                        ShowAsMiniApp = suggestion.ShowAsMiniApp,
                        ActionId = action.Definition.Id,
                        ActionValues = suggestion.Values ?? actionValues,
                        Arguments = suggestion.Description
                    };
                    _lastSearchItems.Add(item);
                    if (item.ShowAsMiniApp && IsQuickAccessContext(value) && !IsVerticalEmptySearch)
                        PinnedItems.Insert(0, item);
                    else
                        Items.Insert(0, item);
                }
            }
        }

        var transientKeys = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < _lastSearchItems.Count; index++)
        {
            var item = _lastSearchItems[index];
            if (item.ActionId is null && !item.ShowAsMiniApp) continue;

            var key = item.OnlyKey;
            if (string.IsNullOrWhiteSpace(key) || !transientKeys.Add(key))
            {
                key = $"\u0001query-suggestion:{index}";
                transientKeys.Add(key);
            }

            _lastTransientSearchEntries.Add(new SearchEntry
            {
                OnlyKey = key,
                DisplayName = Lang.Get(item.ItemDisplayName),
                FileType = item.FileType,
                Arguments = item.Arguments,
                IconSymbol = item.IconSymbol
            });
            _lastTransientSearchItems.Add(key, item);
        }

        ShowPinnedItems = PinnedItems.Count > 0;
        UpdateSelection();
    }

    private bool IsQuickAccessContext(string? value) =>
        string.IsNullOrEmpty(value) && InputDatas.Count == 0;

    public void ToSearch(string? value)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => ToSearch(value));
            return;
        }

        var version = Interlocked.Increment(ref _searchVersion);
        IsSemanticSearching = false;
        CancelEverythingAvailabilityCheck();
        _isEverythingLoading = false;
        LoadMoreEverythingCommand.NotifyCanExecuteChanged();
        CheckEverythingAvailabilityCommand.NotifyCanExecuteChanged();

        if (string.IsNullOrEmpty(value) && !IsDirectorySearch)
        {
            IsSemanticSearchPending = false;
            Interlocked.Exchange(ref _searchCancellation, null)?.Cancel();
            LoadLast();
            return;
        }
        ShowPinnedItems = false;
        SelectedPinnedItem = null;

        Logger.Debug("搜索变更:" + value);

        value ??= string.Empty;
        var originalValue = value;
        value = value.ToLowerInvariant();
        var everythingPrefix = ConfigManger.Config.everythingSearchPrefix;
        var isEverything = IsDirectorySearch
            || (!string.IsNullOrEmpty(everythingPrefix) && originalValue.StartsWith(everythingPrefix));

        if (isEverything)
        {
            Items.Clear();
            PinnedItems.Clear();
            _resultContexts.Clear();
            PreviewModeOverride = null;
            IsPreviewMode = false;
            SelectedItem = null;
        }
        else if (PinnedItems.Count > 0)
        {
            PinnedItems.Clear();
        }

        if (!IsDirectorySearch) ProcessInputData(originalValue, InputDataAnalyzeTimeFlags.InputChanged, deferActionSuggestions: true);
        else InputDatas.Clear();

        if (isEverything)
        {
            IsSemanticSearchPending = false;
            IsEverythingMode = true;
            var cancellation = new CancellationTokenSource();
            Interlocked.Exchange(ref _searchCancellation, cancellation)?.Cancel();

            if (IsDirectorySearch)
            {
                // Balance user groups inside the fixed scope, including partially typed queries.
                var openGroups = 0;
                var missingOpenGroups = 0;
                var quoted = false;
                foreach (var character in originalValue)
                {
                    if (character == '"') quoted = !quoted;
                    else if (!quoted && character == '<') openGroups++;
                    else if (!quoted && character == '>')
                    {
                        if (openGroups > 0) openGroups--;
                        else missingOpenGroups++;
                    }
                }
                var query = new string('<', missingOpenGroups) + originalValue +
                            (quoted ? "\"" : string.Empty) + new string('>', openGroups);
                _everythingQuery = $"\"{DirectorySearchPath!.TrimEnd('\\', '/')}\\\"" +
                                   (string.IsNullOrWhiteSpace(query) ? string.Empty : $" <{query}>");
            }
            else _everythingQuery = originalValue[everythingPrefix.Length..];
            _everythingOffset = 0;
            _everythingHasMore = true;
            LoadMoreEverythingCommand.NotifyCanExecuteChanged();

            RefreshFileTypes();
            UpdateDisplayMode();

            if (!string.IsNullOrEmpty(_everythingQuery))
            {
                _ = LoadMoreEverythingAsync();
            }
            else
            {
                _ = CheckEverythingAvailabilityAsync();
            }
        }
        else
        {
            IsEverythingMode = false;
            var cancellation = new CancellationTokenSource();
            Interlocked.Exchange(ref _searchCancellation, cancellation)?.Cancel();
            var actionValues = new Dictionary<string, object?>
            {
                ["inputs"] = InputDatas.ToArray(),
                ["text"] = originalValue
            };
            var actionContext = new ActionContext(ActionOrigin.Search, actionValues, originalValue,
                text => IndexService.MatchesPinyinText(text, originalValue));
            var transientEntries = new List<SearchEntry>(_lastTransientSearchEntries);
            var transientItems = new Dictionary<string, SearchViewItem>(_lastTransientSearchItems, StringComparer.Ordinal);
            ActiveSearchTask = Task.Run(async () =>
            {
                try
                {
                    await SearchPinyinInBackgroundAsync(
                        value,
                        originalValue,
                        version,
                        transientEntries,
                        transientItems,
                        actionContext,
                        cancellation.Token);
                }
                catch (OperationCanceledException)
                {
                    // A newer query superseded this result.
                }
                catch (Exception exception)
                {
                    Logger.Error(exception, "Search failed");
                }
                finally
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (Volatile.Read(ref _searchVersion) == version)
                        {
                            IsSemanticSearching = false;
                            IsSemanticSearchPending = false;
                        }
                    });
                }
            });
        }
    }

    private async Task SearchEverythingInBackgroundAsync(
        string query,
        int offset,
        int count,
        EverythingSortOrder sortOrder,
        int version,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var appTool = ServiceManager.Services.GetRequiredService<IAppToolService>();

        var results = appTool.SearchWithEverything(query, offset, count, sortOrder, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (Volatile.Read(ref _searchVersion) != version) return;

            IsEverythingAvailable = true;

            if (offset == 0)
            {
                Items.Clear();
            }

            if (results.Count > 0)
            {
                Items.AddRange(results);
            }

            _everythingOffset = offset + results.Count;
            _everythingHasMore = results.Count >= count;

            RefreshFileTypes();
            UpdateDisplayMode();
            LoadMoreEverythingCommand.NotifyCanExecuteChanged();
        });
    }

    private bool CanLoadMoreEverything => IsEverythingMode && !_isEverythingLoading && _everythingHasMore && !string.IsNullOrEmpty(_everythingQuery);

    [RelayCommand(CanExecute = nameof(CanLoadMoreEverything))]
    public async Task LoadMoreEverythingAsync()
    {
        if (!CanLoadMoreEverything) return;
        CancelEverythingAvailabilityCheck();

        var version = Volatile.Read(ref _searchVersion);
        var query = _everythingQuery;
        var sortOrder = EverythingSortOrder;
        var offset = _everythingOffset;
        var token = _searchCancellation?.Token ?? CancellationToken.None;
        if (token.IsCancellationRequested) return;

        _isEverythingLoading = true;
        LoadMoreEverythingCommand.NotifyCanExecuteChanged();
        CheckEverythingAvailabilityCommand.NotifyCanExecuteChanged();

        try
        {
            await Task.Run(() => SearchEverythingInBackgroundAsync(query, offset, 100, sortOrder, version, token), token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            Logger.Error(exception, "Failed to load more Everything results");
            if (Volatile.Read(ref _searchVersion) == version)
            {
                IsEverythingAvailable = false;
            }
        }
        finally
        {
            if (Volatile.Read(ref _searchVersion) == version)
            {
                _isEverythingLoading = false;
                LoadMoreEverythingCommand.NotifyCanExecuteChanged();
                CheckEverythingAvailabilityCommand.NotifyCanExecuteChanged();
            }
        }
    }

    private async Task SearchPinyinInBackgroundAsync(
        string value,
        string originalValue,
        int version,
        List<SearchEntry> transientEntries,
        Dictionary<string, SearchViewItem> transientItems,
        ActionContext actionContext,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        HashSet<string>? transientKeys = null;
        List<SearchViewItem>? pathItems = null;
        var suggestionIndex = transientEntries.Count;
        var actionRegistry = ServiceManager.Services.GetService<IActionRegistry>();
        if (actionRegistry is not null)
        {
            foreach (var action in actionRegistry.GetActions(ActionSurface.Search))
            foreach (var suggestion in action.GetSuggestions(actionContext))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var item = new SearchViewItem
                {
                    ItemDisplayName = suggestion.DisplayName,
                    FileType = suggestion.FileType,
                    GetIconAction = suggestion.GetIconAction,
                    OnlyKey = suggestion.OnlyKey ?? action.Definition.Id,
                    IconSymbol = suggestion.IconSymbol ?? action.Definition.IconSymbol,
                    IsVisible = true,
                    ShowAsMiniApp = suggestion.ShowAsMiniApp,
                    ActionId = action.Definition.Id,
                    ActionValues = suggestion.Values ?? actionContext.Values,
                    Arguments = suggestion.Description
                };
                // A resolved path is an exact match, even though its action label only shows the leaf name.
                if (action is PathAnalyzer)
                {
                    (pathItems ??= []).Add(item);
                    continue;
                }
                transientKeys ??= new HashSet<string>(transientItems.Keys, StringComparer.Ordinal);
                var key = item.OnlyKey;
                if (string.IsNullOrWhiteSpace(key) || !transientKeys.Add(key))
                {
                    do
                    {
                        key = $"\u0001query-suggestion:{suggestionIndex++}";
                    } while (!transientKeys.Add(key));
                }
                else
                {
                    suggestionIndex++;
                }
                transientEntries.Add(new SearchEntry
                {
                    OnlyKey = key,
                    DisplayName = Lang.Get(item.ItemDisplayName),
                    FileType = item.FileType,
                    Arguments = item.Arguments,
                    IconSymbol = item.IconSymbol
                });
                transientItems.Add(key, item);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        var pinyinResults = Index.SearchPinyin(
            value,
            100,
            cancellationToken,
            transientEntries);
        cancellationToken.ThrowIfCancellationRequested();
        var pinyinItems = CreateSearchItems(pinyinResults, transientItems);
        if (pathItems is not null)
        {
            pinyinItems.InsertRange(0, pathItems);
        }
        else if (pinyinItems.Count == 0)
        {
            pinyinItems.AddRange([
                new SearchViewItem
                {
                    ItemDisplayName = Lang.Get("lang.kitopia.add_to_note") + originalValue,
                    FileType = FileType.便签,
                    OnlyKey = originalValue,
                    IconSymbol = 0xF6EC,
                    IsVisible = true
                },
                new SearchViewItem
                {
                    ItemDisplayName = Lang.Get("lang.kitopia.search_the_web") + originalValue,
                    FileType = FileType.URL,
                    OnlyKey = "https://www.bing.com/search?q=" + originalValue,
                    IconSymbol = 62555,
                    IsVisible = true
                }
            ]);
        }
        var willSearchSemantically = ConfigManger.Config.enableSemanticSearch
            && pathItems is null
            && SearchIndex.ShouldSearchSemantically(value, pinyinResults.Count);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (Volatile.Read(ref _searchVersion) != version || cancellationToken.IsCancellationRequested) return;
            IsSemanticSearchPending = willSearchSemantically;
            _resultContexts.Clear();
            PreviewModeOverride = null;
            SelectedItem = null;
            var analyzerItems = _lastSearchItems
                .Where(item => item.ActionId is null && !item.ShowAsMiniApp)
                .ToList();
            Items.Clear();
            foreach (var item in pinyinItems)
            {
                if (item.ActionId is not null && !_lastSearchItems.Contains(item))
                    _lastSearchItems.Add(item);
            }
            if (analyzerItems.Count > 0)
            {
                analyzerItems.AddRange(pinyinItems);
                Items.AddRange(analyzerItems);
            }
            else if (pinyinItems.Count > 0)
            {
                Items.AddRange(pinyinItems);
            }
            RefreshFileTypes();
            UpdateDisplayMode();
        });

        if (pathItems is not null || !SearchIndex.ShouldSearchSemantically(value, pinyinResults.Count)) return;
        await Task.Delay(
            TimeSpan.FromMilliseconds(Math.Max(100, ConfigManger.Config.semanticSearchDebounceMilliseconds)),
            cancellationToken);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (Volatile.Read(ref _searchVersion) == version && !cancellationToken.IsCancellationRequested)
                IsSemanticSearching = true;
        });
        var rawResults = await Index.SearchAsync(value, 100, cancellationToken, pinyinResults);
        cancellationToken.ThrowIfCancellationRequested();
        if (rawResults.Count == 0) return;

        var existingItems = pinyinResults.Count == 0
            ? null
            : pinyinItems.ToDictionary(item => item.OnlyKey, StringComparer.Ordinal);
        var resultsToAdd = CreateSearchItems(rawResults, existingItems);
        Dispatcher.UIThread.Post(() =>
        {
            if (Volatile.Read(ref _searchVersion) != version) return;
            var selectedItem = SelectedItem;
            var insertionIndex = Items.TakeWhile(item => !pinyinItems.Contains(item)).Count();
            foreach (var item in pinyinItems)
            {
                if (!resultsToAdd.Contains(item)) Items.Remove(item);
            }
            for (var index = 0; index < resultsToAdd.Count; index++)
            {
                var item = resultsToAdd[index];
                var currentIndex = Items.IndexOf(item);
                if (currentIndex < 0)
                    Items.Insert(insertionIndex + index, item);
                else if (currentIndex != insertionIndex + index)
                    Items.Move(currentIndex, insertionIndex + index);
            }
            UpdateResultContexts(rawResults);
            if (selectedItem is not null && ItemsViewList.Contains(selectedItem)) SelectedItem = selectedItem;

            if (Items.Any(item => !FileTypes.Any(filter => filter.FileType == item.FileType))
                || FileTypes.Any(filter => !Items.Any(item => item.FileType == filter.FileType)))
                RefreshFileTypes();
            UpdateDisplayMode(preserveDisplayMode: true);
        });
    }

    private List<SearchViewItem> CreateSearchItems(IReadOnlyList<SearchIndexResult> results,
        IReadOnlyDictionary<string, SearchViewItem>? existingItems = null)
    {
        const int limit = 100;
        var resultItems = new List<SearchViewItem>(Math.Min(results.Count, limit));
        var config = ConfigManger.Config;
        HashSet<string>? starredKeys = null;
        if (config.managedIndexFiles.Count > 0 || config.managedIndexDirectories.Count > 0)
        {
            starredKeys = new HashSet<string>(
                config.managedIndexFiles.Count + config.managedIndexDirectories.Count,
                StringComparer.OrdinalIgnoreCase);
            foreach (var path in config.managedIndexFiles) starredKeys.Add(path);
            foreach (var path in config.managedIndexDirectories) starredKeys.Add(path);
        }

        HashSet<string>? pinnedKeys = config.alwayShows.Count > 0
            ? new HashSet<string>(config.alwayShows, StringComparer.Ordinal)
            : null;

        foreach (var result in SearchResultRanker.Rank(results, config.lastOpens, DateTime.Now))
        {
            if (existingItems is not null && existingItems.TryGetValue(result.Source.OnlyKey, out var item))
            {
                if (result.CharMatchResults is not null) item.PinyinItem = result.CharMatchResults;
                resultItems.Add(item);
            }
            else
            {
                resultItems.Add(ToSearchViewItem(result, starredKeys, pinnedKeys));
            }
            if (resultItems.Count >= limit) return resultItems;
        }

        return resultItems;
    }

    private static SearchViewItem ToSearchViewItem(
        SearchIndexResult result,
        HashSet<string>? starredKeys,
        HashSet<string>? pinnedKeys)
    {
        var item = result.Source.ToSearchViewItem();
        item.PinyinItem = result.CharMatchResults;
        if (starredKeys is not null && starredKeys.Contains(item.OnlyKey))
        {
            item.IsStared = true;
        }

        if (pinnedKeys is not null && pinnedKeys.Contains(item.OnlyKey))
        {
            item.IsPined = true;
        }

        return item;
    }

    private void UpdateResultContexts(IEnumerable<SearchIndexResult> results)
    {
        _resultContexts.Clear();
        foreach (var result in results)
        {
            _resultContexts[result.Source.OnlyKey] = new SearchResultContext(result.SemanticContentChunkIndex);
        }
    }

    public void UpdateSelection(bool resetToDefault = false)
    {
        if (!resetToDefault
            && ((ShowPinnedItems && SelectedPinnedItem is not null && PinnedItems.Contains(SelectedPinnedItem))
                || (SelectedItem is not null && ItemsViewList.Contains(SelectedItem))))
            return;

        SelectedPinnedItem = ShowPinnedItems ? PinnedItems.FirstOrDefault() : null;
        SelectedItem = SelectedPinnedItem is null ? ItemsViewList.FirstOrDefault() : null;
    }

    private void UpdateDisplayMode(bool preserveDisplayMode = false)
    {
        CanUsePreview = !NowInSelectMode
                        && (IsDirectorySearch || !string.IsNullOrWhiteSpace(Search))
                        && Items.Any(SearchDisplayPolicy.IsPreviewCandidate);

        var usePreview = preserveDisplayMode && SelectedItem is not null && ItemsViewList.Contains(SelectedItem)
            ? IsPreviewMode
            : PreviewModeOverride ?? (!IsEverythingMode &&
                SearchDisplayPolicy.ShouldUsePreview(NowInSelectMode, Search, Items, _resultContexts));
        IsPreviewMode = CanUsePreview && usePreview;

        if (!IsPreviewMode) _lastClickedPreviewItem = null;
        UpdateSelection();
        UpdatePreview(SelectedItem);
        RefreshProcessUsageTargets();
    }

    private void UpdatePreview(SearchViewItem? item)
    {
        if (!IsPreviewMode || item is null || !SearchDisplayPolicy.IsPreviewCandidate(item))
        {
            if (FilePreview.SelectedPath.Length > 0) _ = FilePreview.SetFilesAsync([]);
            return;
        }

        if (FilePreview.CurrentRootPath == item.OnlyKey) return;
        _ = FilePreview.SetFilesAsync([item.OnlyKey]);
    }

    public void ClickItem(SearchViewItem item)
    {
        if (IsPreviewMode && SearchDisplayPolicy.IsPreviewCandidate(item))
        {
            if (ReferenceEquals(item, _lastClickedPreviewItem) && ReferenceEquals(item, SelectedItem))
            {
                _lastClickedPreviewItem = null;
                OpenFile(item);
                return;
            }

            SelectedItem = item;
            _lastClickedPreviewItem = item;
            return;
        }

        _lastClickedPreviewItem = null;
        OpenFile(item);
    }

    public void ActivateItem(SearchViewItem? item)
    {
        _lastClickedPreviewItem = null;
        if (item is not null && IsPreviewMode && SearchDisplayPolicy.IsPreviewCandidate(item)
            && !ReferenceEquals(item, SelectedItem))
        {
            SelectedItem = item;
            return;
        }

        OpenFile(item);
    }

    private void RefreshFileTypes()
    {
        if (!IsEverythingMode)
        {
            var nextTypes = Items.Select(item => item.FileType).Distinct().ToList();
            var unchanged = FileTypes.Count == nextTypes.Count
                && FileTypes.All(filter => !filter.IsChecked)
                && !FileTypes.Where((filter, index) => filter.FileType != nextTypes[index]).Any();
            if (!unchanged)
            {
                FileTypes.Clear();
                foreach (var fileType in nextTypes)
                {
                    FileTypes.Add(new FileTypeFilter { FileType = fileType, IsChecked = false });
                }
            }
        }
        else
        {
            FileTypes.Clear();
        }

        ShowFileTypeFilter = FileTypes.Count > 0;
    }

    /// <summary>
    /// Tells the usage sampler which applications the current results reference. Only rows whose
    /// key is an executable path map to a process, so unrelated results never trigger sampling.
    /// </summary>
    public void RefreshProcessUsageTargets()
    {
        var usage = ServiceManager.Services?.GetService<IProcessUsageService>();
        if (usage is null) return;

        usage.SetTargets(Items
            .Concat(PinnedItems)
            .Select(item => ProcessUsageService.TryResolveProcessName(item, out var name) ? name : null)
            .OfType<string>());
    }

    public void SetProcessUsageEnabled(bool enabled)
    {
        var usage = ServiceManager.Services?.GetService<IProcessUsageService>();
        if (usage is null) return;

        usage.Enabled = enabled;
        if (enabled) RefreshProcessUsageTargets();
    }
    

    public void SetSelectMode(bool flag, Action<SearchViewItem?> action)
    {
        NowInSelectMode = flag;
        _selectAction = action;
    }

    [RelayCommand]
    public void OpenFile(SearchViewItem? item)
    {
        if (item is null)
        {
            return;
        }
        var search = Search;
        var inputs = PastedInputs.ToArray();
        if (!NowInSelectMode)
            WeakReferenceMessenger.Default.Send("a", "SearchWindowClose");

        Task.Run(() =>
        {
            if (NowInSelectMode)
            {
                _selectAction?.Invoke(item);
                NowInSelectMode = false;
                WeakReferenceMessenger.Default.Send("a", "SearchWindowClose");
                return;
            }

            try
            {
                ServiceManager.Services.GetService<ISearchItemTool>()!.OpenFile(item, search);
            }
            finally
            {
                GC.KeepAlive(inputs);
            }
        });
        
        Search = "";
    }

    [RelayCommand]
    private void IgnoreItem(SearchViewItem searchViewItem)
    {
        Dispatcher.UIThread.InvokeAsync(() =>
        {
            Items.Remove(searchViewItem);
            UpdateSelection();
        });
        ServiceManager.Services.GetService<ISearchItemTool>()!.IgnoreItem(searchViewItem);
    }

    [RelayCommand]
    private void OpenFolder(object searchViewItem)
    {
        Search = "";
        WeakReferenceMessenger.Default.Send("a", "SearchWindowClose");
        ServiceManager.Services.GetService<ISearchItemTool>()!.OpenFolder((SearchViewItem?)searchViewItem);
    }

    [RelayCommand]
    private void RunAsAdmin(object searchViewItem)
    {
        Search = "";
        WeakReferenceMessenger.Default.Send("a", "SearchWindowClose");
        ServiceManager.Services.GetService<ISearchItemTool>()!.RunAsAdmin((SearchViewItem?)searchViewItem);
    }

    [RelayCommand]
    private void Star(SearchViewItem item)
    {
        ServiceManager.Services.GetService<ISearchItemTool>()!.Star(item);
    }

    [RelayCommand]
    private void Pin(object searchViewItem)
    {
        var item = (SearchViewItem)searchViewItem;
        if (string.IsNullOrEmpty(item.OnlyKey)) return;
        Logger.Debug("添加常驻" + item.OnlyKey);
        //Items.ResetItem(index);

        ServiceManager.Services.GetService<ISearchItemTool>()!.Pin(item);
        if (IsVerticalEmptySearch)
        {
            LoadLast();
            return;
        }
        if (item.IsPined)
        {
            if (!PinnedItems.Contains(item)) PinnedItems.Insert(0, item);
        }
        else
        {
            if (PinnedItems.Contains(item)) PinnedItems.Remove(item);
        }

        if (string.IsNullOrEmpty(Search)) ShowPinnedItems = PinnedItems.Count > 0;
        UpdateSelection();
    }

    [RelayCommand]
    private void OpenFolderInTerminal(object searchViewItem)
    {
        Search = "";
        WeakReferenceMessenger.Default.Send("a", "SearchWindowClose");
        ServiceManager.Services.GetService<ISearchItemTool>()!.OpenFolderInTerminal((SearchViewItem?)searchViewItem);
    }


    public void UpdateFilter()
    {
        if (FileTypes.All(e => !e.IsChecked))
            ItemsView.ResetFilter();
        else
            ItemsView.AttachFilter(e => FileTypes.Any(fileTypeFilter =>
                fileTypeFilter.FileType == e.FileType && fileTypeFilter.IsChecked));
        UpdateDisplayMode(preserveDisplayMode: true);
    }

    public bool IsIndexed(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            path = Path.GetFullPath(path);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        return ConfigManger.Config.managedIndexFiles.Contains(path, StringComparer.OrdinalIgnoreCase)
               || ConfigManger.Config.managedIndexDirectories.Contains(path, StringComparer.OrdinalIgnoreCase);
    }

    public void AddToIndex(string path)
    {
        path = Path.GetFullPath(path);
        var isDirectory = Directory.Exists(path);
        var target = isDirectory
            ? ConfigManger.Config.managedIndexDirectories
            : ConfigManger.Config.managedIndexFiles;
        if (target.Contains(path, StringComparer.OrdinalIgnoreCase)) return;
        target.Add(path);
        ConfigManger.Save();
        _ = ServiceManager.Services.GetRequiredService<IIndexMaintenanceService>()
            .RefreshManagedFilesAsync()
            .ContinueWith(task => Logger.Warning(task.Exception, "Failed to refresh managed file {Path}.", path),
                TaskContinuationOptions.OnlyOnFaulted);
    }

    public void RemoveFromIndex(string path)
    {
        var removed = RemoveManagedPath(ConfigManger.Config.managedIndexDirectories, path)
                      | RemoveManagedPath(ConfigManger.Config.managedIndexFiles, path);
        if (removed)
        {
            ConfigManger.Save();
            _ = ServiceManager.Services.GetRequiredService<IIndexMaintenanceService>()
                .RefreshManagedFilesAsync()
                .ContinueWith(task => Logger.Warning(task.Exception, "Failed to refresh managed files after removing {Path}.", path),
                    TaskContinuationOptions.OnlyOnFaulted);
        }
    }

    private static bool RemoveManagedPath(IList<string> paths, string path)
    {
        var removed = false;
        for (var index = paths.Count - 1; index >= 0; index--)
        {
            if (!string.Equals(paths[index], path, StringComparison.OrdinalIgnoreCase)) continue;
            paths.RemoveAt(index);
            removed = true;
        }

        return removed;
    }

    public bool IsPinned(string path)
    {
        return SearchPinState.IsPinned(ConfigManger.Config.alwayShows, path);
    }

    public void SetPinned(string path, bool pinned)
    {
        var hasEntry = Index.TryGetValue(path, out var entry);
        if (pinned && !hasEntry) return;
        var configChanged = SearchPinState.SetPinned(ConfigManger.Config.alwayShows, path, pinned);

        if (configChanged) ConfigManger.Save();
        RunOnUiThread(() =>
        {
            if (IsVerticalEmptySearch)
            {
                LoadLast();
                return;
            }
            var item = PinnedItems.FirstOrDefault(e => e.OnlyKey == path);
            if (pinned)
            {
                item ??= entry.ToSearchViewItem();
                item.IsPined = true;
                if (!PinnedItems.Contains(item)) PinnedItems.Insert(0, item);
            }
            else if (item is not null)
            {
                item.IsPined = false;
                PinnedItems.Remove(item);
            }

            var indexedItem = Items.FirstOrDefault(e => e.OnlyKey == path);
            if (indexedItem is not null) indexedItem.IsPined = pinned;

            if (string.IsNullOrEmpty(Search)) ShowPinnedItems = PinnedItems.Count > 0;
            UpdateSelection();
        });
    }
}
