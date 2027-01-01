using System.Collections.ObjectModel;
using System.Text.Json;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Kitopia.Feature.Localization;
using Kitopia.Desktop.Abstractions.Shell;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Features.CustomScenario.Services;
using Kitopia.Desktop.Features.CustomScenario.ViewModels;
using Kitopia.Desktop.Features.CustomScenario.Views;
using Kitopia.Desktop.Features.Services;
using Kitopia.Desktop.Features.Services.Account;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.Services.Plugin;
using Kitopia.Desktop.Features.Utils;
using Kitopia.Desktop.Features.UI.UiControls.Plugin;
using Kitopia.Desktop.Features.ViewModel.Pages.plugin;
using PluginCore;
using PluginCore.Notifications;
using Ursa.Controls;
using PluginInfoUiHelper = Kitopia.Desktop.Features.Services.Plugin.PluginInfoUiHelper;

namespace Kitopia.Desktop.Features.ViewModel.Pages;

public sealed record PlatformOption(string Label, string Value);

public sealed partial class MarketPageViewModel : ObservableObject, IDisposable
{
    private const int DefaultPageSize = 12;

    [ObservableProperty] private ObservableCollection<PluginInfoUiHelper> _plugins = new();
    private int _currentPage = 1;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanNextPage), nameof(HasMultiplePages), nameof(PageDisplayText))]
    private int _totalPages = 1;
    [ObservableProperty] private int _totalCount;
    [ObservableProperty] private int _pageSize = DefaultPageSize;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private string _keyword = string.Empty;
    [ObservableProperty] private PlatformOption _selectedPlatform;
    [ObservableProperty] private string _targetPageText = string.Empty;
    [ObservableProperty] private ObservableCollection<ScenarioMarketItem> _scenarios = new();
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPluginMarket), nameof(IsScenarioMarket), nameof(IsMyScenarioMarket),
        nameof(ItemCountText))]
    private int _selectedMarketTab;
    [ObservableProperty] private string? _loadError;

    private bool _disposed;
    private bool _debouncing;
    private CancellationTokenSource? _loadRequest;
    private readonly IAccountService? _accountService;
    private readonly HttpClient? _client;
    private readonly IScenarioUploadService? _upload;
    private readonly IWindowTool? _windows;
    private readonly IPromptService? _prompt;
    private readonly INotificationService? _notifications;
    private readonly IDesktopShell? _shell;

    private static IReadOnlyList<PlatformOption> CreatePlatformOptions()
    {
        var currentRid = PluginNetworkService.GetCurrentRuntimeIdentifier();
        return
        [
            new(Lang.Get("lang.kitopia.all_platforms"), ""),
            new(Lang.Format("lang.kitopia.current_device_format", PluginInfoUiHelper.FormatPlatformName(currentRid)), currentRid),
            new("Windows (x64 / ARM64)", "windows"),
            new("macOS (x64 / ARM64)", "osx"),
            new("Linux (x64 / ARM64)", "linux"),
            new("Windows x64", "win-x64"),
            new("Windows ARM64", "win-arm64"),
            new("macOS x64", "osx-x64"),
            new("macOS ARM64", "osx-arm64"),
            new("Linux x64", "linux-x64"),
            new("Linux ARM64", "linux-arm64")
        ];
    }

    public IReadOnlyList<PlatformOption> PlatformOptions { get; } = CreatePlatformOptions();

    public int CurrentPage
    {
        get => _currentPage;
        set
        {
            if (SetPage(value)) _ = LoadPluginsAsync();
        }
    }

    public bool CanPreviousPage => CurrentPage > 1;
    public bool CanNextPage => CurrentPage < TotalPages;
    public bool HasMultiplePages => TotalPages > 1;
    public string PageDisplayText => $"{CurrentPage} / {TotalPages}";
    public bool HasNoPlugins => !IsLoading && LoadError is null && Plugins.Count == 0;
    public bool HasNoScenarios => !IsLoading && LoadError is null && Scenarios.Count == 0;
    public bool IsPluginMarket => SelectedMarketTab == 0;
    public bool IsScenarioMarket => SelectedMarketTab != 0;
    public bool IsMyScenarioMarket => SelectedMarketTab == 2;
    public IReadOnlyList<string> MarketTabs { get; } = [Lang.Get("lang.kitopia.plugins"), Lang.Get("lang.kitopia.scenarios"), Lang.Get("lang.kitopia.my_scenarios")];
    public string ItemCountText => Lang.Format(IsPluginMarket ? "lang.kitopia.value_plugins" : "lang.kitopia.value_scenarios", TotalCount);

    partial void OnSelectedMarketTabChanged(int value) => _ = LoadPluginsAsync(resetPage: true);

    partial void OnTotalCountChanged(int value) => OnPropertyChanged(nameof(ItemCountText));

    public MarketPageViewModel(IAccountService? accountService = null, IScenarioUploadService? upload = null,
        IWindowTool? windows = null, IPromptService? prompt = null, INotificationService? notifications = null,
        IDesktopShell? shell = null, HttpClient? client = null)
    {
        _accountService = accountService;
        _client = client;
        _upload = upload;
        _windows = windows;
        _prompt = prompt;
        _notifications = notifications;
        _shell = shell;
        _selectedPlatform = PlatformOptions[0];
        if (_accountService is null) return;
        _accountService.UserStateChanged += OnUserStateChanged;
        _ = LoadPluginsAsync();
    }

    private void OnUserStateChanged(UserInfo? user)
    {
        void Refresh()
        {
            if (_disposed) return;
            ClearResults();
            _ = LoadPluginsAsync();
        }
        if (Avalonia.Application.Current == null || Dispatcher.UIThread.CheckAccess()) Refresh();
        else Dispatcher.UIThread.Post(Refresh);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_accountService is not null) _accountService.UserStateChanged -= OnUserStateChanged;
        _loadRequest?.Cancel();
        _loadRequest = null;
        ClearPlugins();
        Scenarios.Clear();
    }

    private void ClearPlugins()
    {
        foreach (var plugin in Plugins) plugin.Dispose();
        Plugins.Clear();
    }

    private void ClearResults()
    {
        ClearPlugins();
        Scenarios.Clear();
        TotalCount = 0;
        TotalPages = 1;
        SetPage(1);
    }

    partial void OnKeywordChanged(string value) => _ = LoadPluginsAsync(resetPage: true, debounce: true);

    partial void OnSelectedPlatformChanged(PlatformOption value) => _ = LoadPluginsAsync(resetPage: true);

    // A filter reset or failed request updates pagination without starting a second load.
    private bool SetPage(int value)
    {
        if (!SetProperty(ref _currentPage, value, nameof(CurrentPage))) return false;
        OnPropertyChanged(nameof(CanPreviousPage));
        OnPropertyChanged(nameof(CanNextPage));
        OnPropertyChanged(nameof(PageDisplayText));
        return true;
    }

    [RelayCommand]
    private void PreviousPage()
    {
        if (CanPreviousPage)
        {
            CurrentPage--;
        }
    }

    [RelayCommand]
    private void NextPage()
    {
        if (CanNextPage)
        {
            CurrentPage++;
        }
    }

    [RelayCommand]
    private void JumpToPage()
    {
        if (int.TryParse(TargetPageText?.Trim(), out var target) && target >= 1 && target <= TotalPages)
        {
            TargetPageText = string.Empty;
            CurrentPage = target;
        }
        else
        {
            TargetPageText = string.Empty;
        }
    }

    [RelayCommand]
    private void Search()
    {
        if (CurrentPage == 1 && IsLoading && !_debouncing) return;
        _ = LoadPluginsAsync(resetPage: true);
    }

    private async Task LoadPluginsAsync(bool resetPage = false, bool debounce = false)
    {
        if (_disposed) return;
        if (resetPage) SetPage(1);
        if (_accountService is null) return;
        using var request = new CancellationTokenSource();
        var previous = _loadRequest;
        _loadRequest = request;
        previous?.Cancel();
        _debouncing = debounce;
        IsLoading = true;
        LoadError = null;
        OnPropertyChanged(nameof(HasNoPlugins));
        OnPropertyChanged(nameof(HasNoScenarios));
        try
        {
            if (debounce)
            {
                await Task.Delay(250, request.Token);
                if (request.IsCancellationRequested) return;
                _debouncing = false;
            }
            if (IsScenarioMarket)
            {
                var scenarios = await ScenarioMarketService.GetScenariosAsync(
                    CurrentPage, PageSize, Keyword, IsMyScenarioMarket, request.Token, account: _accountService, httpClient: _client);
                if (request.IsCancellationRequested) return;
                Scenarios.Clear();
                foreach (var item in scenarios.Items) Scenarios.Add(item);
                TotalCount = scenarios.TotalCount;
                TotalPages = Math.Max(scenarios.TotalPages, 1);
                return;
            }
            var page = await PluginNetworkService.GetPluginsAsync(
                CurrentPage,
                PageSize,
                Keyword,
                SelectedPlatform?.Value, request.Token, _accountService, _client);

            if (request.IsCancellationRequested) return;
            if (page?.Items is null)
            {
                ClearResults();
                LoadError = Lang.Get("lang.kitopia.plugin_operation_failed");
                return;
            }

            ClearPlugins();
            foreach (var plugin in page.Items)
            {
                Plugins.Add(new PluginInfoUiHelper
                {
                    PluginBaseInfo = plugin.ToPluginBaseInfo(),
                    OnlinePluginInfo = plugin,
                    IsLocal = false,
                    AuthorName = !string.IsNullOrWhiteSpace(plugin.AuthorNickname)
                        ? plugin.AuthorNickname
                        : !string.IsNullOrWhiteSpace(plugin.AuthorUserName)
                            ? plugin.AuthorUserName
                            : null
                });
            }

            TotalCount = page.TotalCount;
            TotalPages = Math.Max(page.TotalPages, 1);
        }
        catch (Exception exception)
        {
            if (request.IsCancellationRequested) return;
            ClearResults();
            LoadError = string.IsNullOrWhiteSpace(exception.Message) ? Lang.Get("lang.kitopia.failed") : exception.Message;
        }
        finally
        {
            if (_loadRequest == request && !_disposed)
            {
                _loadRequest = null;
                IsLoading = false;
                OnPropertyChanged(nameof(HasNoPlugins));
                OnPropertyChanged(nameof(HasNoScenarios));
            }
        }
    }

    [RelayCommand]
    private async Task ShowScenarioDetail(ScenarioMarketItem scenario)
    {
        var viewModel = new ScenarioDetailViewModel(scenario);
        _ = viewModel.InitializeAsync();
        await OverlayDialog.ShowCustomAsync<ScenarioDetail, ScenarioDetailViewModel, object>(viewModel, "LocalHost",
            new OverlayDialogOptions
            {
                CanLightDismiss = true,
                CanDragMove = false,
                IsCloseButtonVisible = false
            });
    }

    [RelayCommand]
    private async Task UploadScenarioVersion(ScenarioMarketItem scenario)
    {
        var local = CustomScenarioManger.CustomScenarios.FirstOrDefault(item =>
            string.Equals(item.Uuid, scenario.SourceUuid, StringComparison.OrdinalIgnoreCase));
        if (local is null)
        {
            await ForegroundNotification.NotifyAsync(Lang.Get("lang.kitopia.cannot_publish_version"), Lang.Get("lang.kitopia.scenario_file_not_found_open_the_scenario_in_the_client_first"), NotificationSeverity.Warning);
            return;
        }

        if (_upload is null) return;
        await _upload.ShowAsync(local, _windows?.GetForegroundWindow());
        _ = LoadPluginsAsync();
    }

    [RelayCommand]
    private async Task EditScenarioInformation(ScenarioMarketItem scenario)
    {
        if (_upload is null) return;
        await _upload.ShowInformationAsync(scenario, _windows?.GetForegroundWindow());
        _ = LoadPluginsAsync();
    }

    [RelayCommand]
    private async Task CancelScenarioReview(ScenarioMarketItem scenario)
    {
        if (scenario.Review is not { Status: 0 } review) return;
        try
        {
            await ScenarioMarketService.CancelReviewAsync(scenario.Id, review.Id);
            await LoadPluginsAsync();
        }
        catch (Exception exception) when (exception is HttpRequestException or InvalidOperationException or JsonException)
        {
            await ForegroundNotification.NotifyAsync(Lang.Get("lang.kitopia.failed_to_cancel_review"), exception.Message, NotificationSeverity.Error);
        }
    }

    [RelayCommand]
    private void WithdrawScenarioRelease(ScenarioMarketItem scenario)
    {
        if (string.IsNullOrWhiteSpace(scenario.LastVersion)) return;
        var title = Lang.Get("lang.kitopia.withdraw_scenario_version");
        var body = Lang.Format("lang.kitopia.withdraw_v_value_this_version_cannot_be_published_again", scenario.LastVersion);
        var confirmLabel = Lang.Get("lang.kitopia.withdraw");
        var cancelLabel = Lang.Get("lang.kitopia.cancel");
        var owner = _windows?.GetForegroundWindow();
        if (owner is not null && _prompt is { } prompt)
        {
            _ = ConfirmWithdrawScenarioReleaseAsync(prompt, owner, title, body, confirmLabel, cancelLabel, scenario);
            return;
        }
        _ = _notifications?.NotifyAsync(new NotificationMessage
        {
            Title = title,
            Body = body,
            Severity = NotificationSeverity.Warning,
            Duration = null,
            Actions =
            [
                new NotificationAction { Label = confirmLabel, IsPrimary = true, Callback = () => _ = WithdrawScenarioReleaseAsync(scenario) },
                new NotificationAction { Label = cancelLabel }
            ]
        });
    }

    private async Task ConfirmWithdrawScenarioReleaseAsync(IPromptService prompt, Avalonia.Controls.Window owner,
        string title, string body, string confirmLabel, string cancelLabel, ScenarioMarketItem scenario)
    {
        if (await prompt.ConfirmAsync(owner, new ConfirmationRequest
            {
                Title = title,
                Body = body,
                ConfirmLabel = confirmLabel,
                CancelLabel = cancelLabel
            }))
        {
            await WithdrawScenarioReleaseAsync(scenario);
        }
    }

    private async Task WithdrawScenarioReleaseAsync(ScenarioMarketItem scenario)
    {
        try
        {
            await ScenarioMarketService.WithdrawReleaseAsync(scenario.Id, scenario.LastVersion!);
            await LoadPluginsAsync();
        }
        catch (Exception exception) when (exception is HttpRequestException or InvalidOperationException or JsonException)
        {
            await ForegroundNotification.NotifyAsync(Lang.Get("lang.kitopia.withdrawal_failed"), exception.Message, NotificationSeverity.Error);
        }
    }

    [RelayCommand]
    private void DeleteScenario(ScenarioMarketItem scenario)
    {
        var title = Lang.Get("lang.kitopia.delete_scenario");
        var body = Lang.Format("lang.kitopia.delete_value_this_cannot_be_undone", scenario.Name);
        var confirmLabel = Lang.Get("lang.kitopia.delete");
        var cancelLabel = Lang.Get("lang.kitopia.cancel");
        var owner = _windows?.GetForegroundWindow();
        if (owner is not null && _prompt is { } prompt)
        {
            _ = ConfirmDeleteScenarioAsync(prompt, owner, title, body, confirmLabel, cancelLabel, scenario);
            return;
        }
        _ = _notifications?.NotifyAsync(new NotificationMessage
        {
            Title = title,
            Body = body,
            Severity = NotificationSeverity.Warning,
            Duration = null,
            Actions =
            [
                new NotificationAction { Label = confirmLabel, IsPrimary = true, Callback = () => _ = DeleteScenarioAsync(scenario) },
                new NotificationAction { Label = cancelLabel }
            ]
        });
    }

    private async Task ConfirmDeleteScenarioAsync(IPromptService prompt, Avalonia.Controls.Window owner,
        string title, string body, string confirmLabel, string cancelLabel, ScenarioMarketItem scenario)
    {
        if (await prompt.ConfirmAsync(owner, new ConfirmationRequest
            {
                Title = title,
                Body = body,
                ConfirmLabel = confirmLabel,
                CancelLabel = cancelLabel
            }))
        {
            await DeleteScenarioAsync(scenario);
        }
    }

    private async Task DeleteScenarioAsync(ScenarioMarketItem scenario)
    {
        try
        {
            await ScenarioMarketService.DeleteAsync(scenario.Id);
            await LoadPluginsAsync();
        }
        catch (Exception exception) when (exception is HttpRequestException or InvalidOperationException or JsonException)
        {
            await ForegroundNotification.NotifyAsync(Lang.Get("lang.kitopia.deletion_failed"), exception.Message, NotificationSeverity.Error);
        }
    }

    [RelayCommand]
    private void ManageScenarios()
    {
        _shell?.Open($"{ConfigManger.WebUrl}/developer/scenarios");
    }

    [RelayCommand]
    private async Task DownloadPlugin(OnlinePluginInfo plugin)
    {
        var versions = await PluginNetworkService.GetAvailableVersionsAsync(plugin.NameSign);
        if (versions is null)
        {
            await ForegroundNotification.NotifyAsync(Lang.Get("lang.kitopia.cannot_retrieve_available_versions"), Lang.Format("lang.kitopia.unable_to_retrieve_versions_for_plugin_value", plugin.Name), NotificationSeverity.Warning);
            return;
        }

        var candidate = PluginNetworkService.SelectInstallCandidate(versions);
        var choices = versions
            .Where(version => !string.IsNullOrWhiteSpace(version.Version) && version.CanInstallOnCurrentPlatform)
            .DistinctBy(version => version.Version, StringComparer.Ordinal)
            .OrderByDescending(version => version == candidate)
            .ToList();

        if (choices.Count == 0)
        {
            var reason = versions.FirstOrDefault(version => version.CanDownloadOnCurrentPlatform)?.CompatibilityText;
            await ForegroundNotification.NotifyAsync(Lang.Get("lang.kitopia.plugin_installation_failed"),
                reason ?? Lang.Format("lang.kitopia.plugins.no_installable_version", plugin.Name), NotificationSeverity.Warning);
            return;
        }

        var versionOptions = choices.Select(version => $"{version.Version} · {version.CompatibilityText}").ToList();

        var owner = _windows?.GetForegroundWindow();
        if (owner is null || _prompt is not { } prompt)
        {
            return;
        }

        var selectedVersion = await prompt.SelectOptionAsync(owner, new SelectionPromptRequest
        {
            Title = Lang.Format("lang.kitopia.download_value", plugin.Name),
            Body = Lang.Get("lang.kitopia.plugins.choose_version"),
            FieldLabel = Lang.Get("lang.kitopia.version"),
            Options = versionOptions,
            InitialOption = versionOptions[0],
            ConfirmLabel = Lang.Get("lang.kitopia.ok"),
            CancelLabel = Lang.Get("lang.kitopia.cancel"),
            Severity = NotificationSeverity.Info
        });
        if (selectedVersion is null) return;
        var selectedIndex = versionOptions.IndexOf(selectedVersion);
        if (selectedIndex >= 0)
            await DownloadSelectedVersionAsync(plugin, choices[selectedIndex].Version);
    }

    private static async Task DownloadSelectedVersionAsync(OnlinePluginInfo plugin, string version)
    {
        var downloaded = await PluginManager.DownloadPluginAndEnable(plugin.NameSign, version);
        if (downloaded)
        {
            await ForegroundNotification.NotifyAsync(Lang.Get("lang.kitopia.plugin_installed"), Lang.Format("lang.kitopia.value_value_downloaded_and_enabled", plugin.Name, version), NotificationSeverity.Success);
            return;
        }

        await ForegroundNotification.NotifyAsync(
            Lang.Get("lang.kitopia.plugin_download_failed"),
            Lang.Format("lang.kitopia.cannot_download_value_value_try_a_version_compatible_with_this_system", plugin.Name, version),
            NotificationSeverity.Warning);
    }

    [RelayCommand]
    private async Task ShowPluginDetail(PluginInfoUiHelper pluginInfoUiHelper)
    {
        var overlayDialogOptions = new OverlayDialogOptions
        {
            CanLightDismiss = true,
            CanDragMove = false,
            IsCloseButtonVisible = false,
        };
        await OverlayDialog.ShowCustomAsync<PluginDetail, PluginDetailViewModel, object>(
            new PluginDetailViewModel(pluginInfoUiHelper, SearchAuthorByName), "LocalHost", overlayDialogOptions);
    }

    [RelayCommand]
    public void SearchAuthor(PluginInfoUiHelper? plugin)
    {
        if (plugin is null) return;
        var authorIdentifier = !string.IsNullOrWhiteSpace(plugin.OnlinePluginInfo?.AuthorUserName)
            ? plugin.OnlinePluginInfo.AuthorUserName
            : plugin.AuthorName;

        SearchAuthorByName(authorIdentifier);
    }

    public void SearchAuthorByName(string? author)
    {
        if (string.IsNullOrWhiteSpace(author)) return;
        Keyword = $"@{author.TrimStart('@')}";
        Search();
    }

    [RelayCommand]
    public void SearchTag(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return;
        Keyword = tag.Trim();
        Search();
    }
}
