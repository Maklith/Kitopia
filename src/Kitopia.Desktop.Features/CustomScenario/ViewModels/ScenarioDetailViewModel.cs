using System.Collections.ObjectModel;
using System.Net.Http;
using System.Text.Json;
using Avalonia.Controls.Notifications;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Irihi.Avalonia.Shared.Contracts;
using Kitopia.Feature.Localization;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Features.CustomScenario.Services;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.Services.Plugin;
using Kitopia.Desktop.Features.Utils;
using Microsoft.Extensions.DependencyInjection;
using NuGet.Versioning;
using PluginCore;

namespace Kitopia.Desktop.Features.CustomScenario.ViewModels;

public partial class ScenarioDetailViewModel : ObservableObject, IDialogContext
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanManage), nameof(HasPendingInformationReview))]
    private ScenarioMarketItem _scenario;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasReleases))]
    private ObservableCollection<ScenarioRelease> _releases = [];

    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private string? _error;
    [ObservableProperty] private bool _isSaving;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasEditingRelease), nameof(EditingReleaseHeader))]
    private ScenarioRelease? _editingRelease;
    [ObservableProperty] private string _editingDetail = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCompatibility), nameof(CanRepairCompatibility), nameof(HasCompatibilityDependencies))]
    private ScenarioCompatibility? _compatibility;
    [ObservableProperty]
    private ScenarioRelease? _compatibilityRelease;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRepairCompatibility))]
    private bool _isCompatibilityBusy;

    public bool CanManage => Scenario.CanManage;
    public bool HasReleases => Releases.Count > 0;
    public bool HasEditingRelease => EditingRelease is not null;
    public bool HasCompatibility => Compatibility is not null;
    public bool CanRepairCompatibility => Compatibility?.CanRepair == true && !IsCompatibilityBusy;
    public bool HasCompatibilityDependencies => Compatibility?.Dependencies.Count > 0;

    public string EditingReleaseHeader => EditingRelease is null ? "" : Lang.Format("lang.kitopia.edit_release_notes_value", EditingRelease.DisplayVersion);
    public bool HasPendingInformationReview => Scenario.Review is { Status: 0 } review && review.Kind != 2;
    public event EventHandler<object?>? RequestClose;

    public ScenarioDetailViewModel(ScenarioMarketItem scenario)
    {
        _scenario = scenario;
    }

    public async Task InitializeAsync()
    {
        await LoadAsync();
    }

    [RelayCommand]
    public void Close() => RequestClose?.Invoke(this, null);

    [RelayCommand]
    private async Task Refresh()
    {
        await LoadAsync();
    }

    private async Task LoadAsync()
    {
        IsLoading = true;
        Error = null;
        try
        {
            var scenario = await ScenarioMarketService.GetScenarioAsync(Scenario.Id);
            var releases = await ScenarioMarketService.GetReleasesAsync(Scenario.Id);
            Scenario = scenario;
            SetReleases(releases);
        }
        catch (Exception exception) when (exception is HttpRequestException or InvalidOperationException or JsonException)
        {
            Error = exception.Message;
        }
        finally
        {
            IsLoading = false;
        }
    }

    internal void SetReleases(IReadOnlyList<ScenarioRelease> releases)
    {
        var recommended = releases.Where(release => release.CanDownload &&
            (release.IsPublished || release.IsPendingReview && release.IsArtifactPublished) &&
            release.DependencySummary?.Matches == true && NuGetVersion.TryParse(release.Version, out _))
            .MaxBy(release => NuGetVersion.Parse(release.Version), VersionComparer.VersionRelease);
        foreach (var release in releases) release.IsRecommended = release == recommended;
        Releases = new ObservableCollection<ScenarioRelease>(releases);
    }

    [RelayCommand]
    private async Task RepairCompatibility()
    {
        if (CompatibilityRelease is null || Compatibility is not { CanRepair: true } compatibility || IsCompatibilityBusy) return;

        IsCompatibilityBusy = true;
        Error = null;
        try
        {
            await compatibility.RepairAsync();
            SetReleases(Releases);
            Compatibility = await ScenarioMarketService.CheckCompatibilityAsync(Scenario.Id, CompatibilityRelease.Version);
        }
        catch (Exception exception)
        {
            Error = exception.Message;
        }
        finally
        {
            IsCompatibilityBusy = false;
        }
    }

    [RelayCommand]
    private void ClearCompatibility()
    {
        if (IsCompatibilityBusy) return;
        Compatibility = null;
        CompatibilityRelease = null;
        Error = null;
    }

    [RelayCommand]
    private async Task ImportRelease(ScenarioRelease? release)
    {
        if (release is null || !release.CanDownload || IsCompatibilityBusy) return;
        IsCompatibilityBusy = true;
        CompatibilityRelease = release;
        Compatibility = null;
        Error = null;
        try
        {
            var imported = await ScenarioMarketService.ImportAsync(Scenario.Id, version: release.Version);
            await ShowToastAsync(Lang.Get("lang.kitopia.scenario_imported"),
                imported.HasInit ? imported.Name : $"{imported.Name}：{imported.InitError}",
                imported.HasInit ? NotificationType.Success : NotificationType.Warning);
        }
        catch (ScenarioCompatibilityException exception)
        {
            Compatibility = exception.Compatibility;
            await ShowToastAsync(Lang.Get("lang.kitopia.scenario_import_failed"), exception.Compatibility.Message, NotificationType.Error);
        }
        catch (Exception exception)
        {
            Error = exception.Message;
            await ShowToastAsync(Lang.Get("lang.kitopia.scenario_import_failed"), exception.Message, NotificationType.Error);
        }
        finally { IsCompatibilityBusy = false; }
    }

    [RelayCommand]
    private async Task UploadVersion()
    {
        var local = CustomScenarioManger.CustomScenarios.FirstOrDefault(item =>
            string.Equals(item.Uuid, Scenario.SourceUuid, StringComparison.OrdinalIgnoreCase));
        if (local is null)
        {
            await ShowToastAsync(Lang.Get("lang.kitopia.cannot_publish_version"), Lang.Get("lang.kitopia.scenario_file_not_found_open_the_scenario_in_the_client_first"), NotificationType.Warning);
            return;
        }

        await ServiceManager.Services.GetRequiredService<IScenarioUploadService>().ShowAsync(
            local, ServiceManager.Services.GetService<IWindowTool>()?.GetForegroundWindow());
        await LoadAsync();
    }

    [RelayCommand]
    private async Task EditInformation()
    {
        await ServiceManager.Services.GetRequiredService<IScenarioUploadService>().ShowInformationAsync(
            Scenario, ServiceManager.Services.GetService<IWindowTool>()?.GetForegroundWindow());
        await LoadAsync();
    }

    [RelayCommand]
    private async Task CancelInformationReview()
    {
        if (Scenario.Review is not { Status: 0 } review || review.Kind == 2) return;
        try
        {
            await ScenarioMarketService.CancelReviewAsync(Scenario.Id, review.Id);
            await LoadAsync();
        }
        catch (Exception exception) when (exception is HttpRequestException or InvalidOperationException or JsonException)
        {
            Error = exception.Message;
        }
    }

    [RelayCommand]
    private void EditReleaseDetail(ScenarioRelease? release)
    {
        if (release is null || !release.CanEdit) return;
        EditingRelease = release;
        EditingDetail = release.CandidateDetail ?? release.Detail;
        Error = null;
    }

    [RelayCommand]
    private void CancelEditReleaseDetail()
    {
        if (!IsSaving) EditingRelease = null;
    }

    [RelayCommand]
    private async Task SaveReleaseDetail()
    {
        if (EditingRelease is null || IsSaving) return;
        if (string.IsNullOrWhiteSpace(EditingDetail) || EditingDetail.Length > 2000)
        {
            Error = Lang.Get("lang.kitopia.release_notes_are_required_and_must_not_exceed_2000_characters");
            return;
        }

        IsSaving = true;
        Error = null;
        try
        {
            await ScenarioMarketService.UpdateReleaseDetailAsync(Scenario.Id, EditingRelease.Version, EditingDetail.Trim());
            EditingRelease = null;
            await ShowToastAsync(Lang.Get("lang.kitopia.release_notes_saved"),
                Scenario.IsPrivate ? Lang.Get("lang.kitopia.release_notes_updated") : Lang.Get("lang.kitopia.release_notes_submitted_for_review"), NotificationType.Success);
            await LoadAsync();
        }
        catch (Exception exception) when (exception is HttpRequestException or InvalidOperationException or JsonException)
        {
            Error = exception.Message;
        }
        finally
        {
            IsSaving = false;
        }
    }

    [RelayCommand]
    private async Task CancelReleaseReview(ScenarioRelease? release)
    {
        if (release is not { CanCancelReview: true, SubmissionId: { } submissionId }) return;
        try
        {
            await ScenarioMarketService.CancelReviewAsync(Scenario.Id, submissionId);
            await LoadAsync();
        }
        catch (Exception exception) when (exception is HttpRequestException or InvalidOperationException or JsonException)
        {
            Error = exception.Message;
        }
    }

    [RelayCommand]
    private void WithdrawRelease(ScenarioRelease? release)
    {
        if (release is not { CanWithdraw: true }) return;
        ServiceManager.Services.GetRequiredService<IToastService>().Show(new ToastRequest
        {
            Header = Lang.Get("lang.kitopia.withdraw_scenario_version"),
            Text = Lang.Format("lang.kitopia.withdraw_value_this_version_will_no_longer_be_downloadable", release.DisplayVersion),
            AutoCloseDelay = null,
            Actions =
            [
                new ToastAction { Text = Lang.Get("lang.kitopia.withdraw"), IsPrimary = true, Callback = () => _ = WithdrawReleaseAsync(release) },
                new ToastAction { Text = Lang.Get("lang.kitopia.cancel") }
            ]
        }, ServiceManager.Services.GetService<IWindowTool>()?.GetForegroundWindow());
    }

    private async Task WithdrawReleaseAsync(ScenarioRelease release)
    {
        try
        {
            await ScenarioMarketService.WithdrawReleaseAsync(Scenario.Id, release.Version);
            await LoadAsync();
        }
        catch (Exception exception) when (exception is HttpRequestException or InvalidOperationException or JsonException)
        {
            Error = exception.Message;
        }
    }

    private static Task ShowToastAsync(string header, string text, NotificationType type)
    {
        return ServiceManager.Services.GetRequiredService<IToastService>().Show(header, text, type,
            ServiceManager.Services.GetService<IWindowTool>()?.GetForegroundWindow());
    }
}
