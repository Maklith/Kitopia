using System.Collections.ObjectModel;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Threading;
using Kitopia.Desktop.Features.Services.Downloads;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Irihi.Avalonia.Shared.Contracts;
using Kitopia.Feature.Localization;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Features.CustomScenario.Services;
using Kitopia.Desktop.Features.Services;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.Services.Plugin;
using Kitopia.Desktop.Features.Utils;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.Notifications;

namespace Kitopia.Desktop.Features.CustomScenario.ViewModels;

public partial class ScenarioDetailViewModel : ObservableObject, IDialogContext
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanManage), nameof(HasPendingInformationReview))]
    private ScenarioMarketItem _scenario;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasReleases), nameof(RecommendedRelease))]
    private ObservableCollection<ScenarioRelease> _releases = [];

    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private string? _error;
    [ObservableProperty] private bool _isSaving;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasEditingRelease), nameof(EditingReleaseHeader))]
    private ScenarioRelease? _editingRelease;
    [ObservableProperty] private string _editingDetail = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCompatibility), nameof(CanRepairCompatibility), nameof(CompatibilityReport), nameof(CanImportOffline))]
    private ScenarioCompatibility? _compatibility;
    [ObservableProperty]
    private ScenarioRelease? _compatibilityRelease;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRepairCompatibility), nameof(CanImportOffline))]
    private bool _isCompatibilityBusy;
    private JsonObject? _verifiedDraft;
    public bool CanImportOffline => !IsCompatibilityBusy && _verifiedDraft != null &&
        Compatibility is { } result && CustomScenarioManger.CanEditOffline(result);

    public bool CanManage => Scenario.CanManage;
    public bool HasReleases => Releases.Count > 0;
    public ScenarioRelease? RecommendedRelease => Releases.FirstOrDefault(release => release.IsRecommended);
    public bool HasEditingRelease => EditingRelease is not null;
    public bool HasCompatibility => Compatibility is not null;
    public bool CanRepairCompatibility => Compatibility?.CanRepair == true && !IsCompatibilityBusy;
    public ScenarioDependencyReport? CompatibilityReport => Compatibility == null ? null : new(Compatibility);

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
    public void Close()
    {
        RepairCompatibilityCommand.Cancel();
        ImportReleaseCommand.Cancel();
        _verifiedDraft = null;
        RequestClose?.Invoke(this, null);
    }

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
        var recommended = ScenarioMarketService.SelectRecommendedRelease(releases);
        foreach (var release in releases) release.IsRecommended = release == recommended;
        Releases = new ObservableCollection<ScenarioRelease>(releases);
    }

    [RelayCommand]
    private async Task RepairCompatibility(CancellationToken cancellationToken)
    {
        if (CompatibilityRelease is not { } release || Compatibility is not { CanRepair: true } compatibility || IsCompatibilityBusy) return;

        IsCompatibilityBusy = true;
        Error = null;
        try
        {
            if (!await compatibility.RepairAsync(cancellationToken)) return;
            // The follow-up check downloads its own artifact; it cannot authorize the previous draft.
            _verifiedDraft = null;
            SetReleases(Releases);
            Compatibility = await ScenarioMarketService.CheckCompatibilityAsync(Scenario.Id, release.Version, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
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
        if (IsCompatibilityBusy)
        {
            RepairCompatibilityCommand.Cancel();
            ImportReleaseCommand.Cancel();
            return;
        }
        _verifiedDraft = null;
        Compatibility = null;
        CompatibilityRelease = null;
        Error = null;
    }

    [RelayCommand]
    private async Task ImportRelease(ScenarioRelease? release, CancellationToken cancellationToken)
    {
        if (release is null || !release.CanDownload || string.IsNullOrWhiteSpace(release.Version) || IsCompatibilityBusy) return;
        IsCompatibilityBusy = true;
        CompatibilityRelease = release;
        Compatibility = null;
        _verifiedDraft = null;
        Error = null;
        JsonObject? verified = null;
        try
        {
            // Keep the same verified artifact for the optional offline choice. Never import from
            // catalogue metadata, a second download, or an unsigned file after a download failure.
            var root = await ScenarioMarketService.DownloadScenarioAsync(Scenario.Id, release.Version,
                PluginNetworkService.HttpClient, DesktopDownloads.Manager, cancellationToken);
            await ScenarioMarketService.ApplyMarketTagsAsync(root, Scenario.Id, null, cancellationToken);
            var uuid = ScenarioMarketService.PrepareImport(root);
            verified = root;
            var imported = await Dispatcher.UIThread.InvokeAsync(() => ScenarioMarketService.ImportVerified(root, uuid, cancellationToken));
            await ForegroundNotification.NotifyAsync(Lang.Get("lang.kitopia.scenario_imported"),
                imported.HasInit ? imported.Name : $"{imported.Name}：{imported.InitError}",
                imported.HasInit ? NotificationSeverity.Success : NotificationSeverity.Warning);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (ScenarioCompatibilityException exception)
        {
            if (cancellationToken.IsCancellationRequested) return;
            _verifiedDraft = verified;
            Compatibility = exception.Compatibility;
            await ForegroundNotification.NotifyAsync(Lang.Get("lang.kitopia.scenario_import_failed"), exception.Compatibility.Message, NotificationSeverity.Error);
        }
        catch (Exception exception)
        {
            Error = exception.Message;
            await ForegroundNotification.NotifyAsync(Lang.Get("lang.kitopia.scenario_import_failed"), exception.Message, NotificationSeverity.Error);
        }
        finally { IsCompatibilityBusy = false; }
    }

    [RelayCommand]
    private void ImportOffline()
    {
        if (!CanImportOffline) return;
        try
        {
            var imported = CustomScenarioManger.ImportOfflineDraft(_verifiedDraft!, Compatibility!);
            ClearCompatibility();
            ServiceManager.RequiredServices.GetRequiredService<ITaskEditorOpenService>().Open(imported);
        }
        catch (Exception exception) { Error = exception.Message; }
    }

    [RelayCommand]
    private async Task UploadVersion()
    {
        var local = CustomScenarioManger.CustomScenarios.FirstOrDefault(item =>
            string.Equals(item.Uuid, Scenario.SourceUuid, StringComparison.OrdinalIgnoreCase));
        if (local is null || local.IsOffline)
        {
            await ForegroundNotification.NotifyAsync(Lang.Get("lang.kitopia.cannot_publish_version"), Lang.Get("lang.kitopia.scenario_file_not_found_open_the_scenario_in_the_client_first"), NotificationSeverity.Warning);
            return;
        }

        var services = ServiceManager.RequiredServices;
        await services.GetRequiredService<IScenarioUploadService>().ShowAsync(
            local, services.GetService<IWindowTool>()?.GetForegroundWindow());
        await LoadAsync();
    }

    [RelayCommand]
    private async Task EditInformation()
    {
        var services = ServiceManager.RequiredServices;
        await services.GetRequiredService<IScenarioUploadService>().ShowInformationAsync(
            Scenario, services.GetService<IWindowTool>()?.GetForegroundWindow());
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
            await ForegroundNotification.NotifyAsync(Lang.Get("lang.kitopia.release_notes_saved"),
                Scenario.IsPrivate ? Lang.Get("lang.kitopia.release_notes_updated") : Lang.Get("lang.kitopia.release_notes_submitted_for_review"), NotificationSeverity.Success);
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
        var services = ServiceManager.RequiredServices;
        var foreground = services.GetService<IWindowTool>()?.GetForegroundWindow();
        var title = Lang.Get("lang.kitopia.withdraw_scenario_version");
        var body = Lang.Format("lang.kitopia.withdraw_value_this_version_will_no_longer_be_downloadable", release.DisplayVersion);
        if (foreground is not null && services.GetService<IPromptService>() is { } prompt)
        {
            _ = ConfirmWithdrawAsync(prompt, foreground, title, body, release);
            return;
        }
        _ = services.GetRequiredService<INotificationService>().NotifyAsync(new NotificationMessage
        {
            Title = title,
            Body = body,
            Severity = NotificationSeverity.Warning,
            Duration = null,
            Actions =
            [
                new NotificationAction { Label = Lang.Get("lang.kitopia.withdraw"), IsPrimary = true, Callback = () => _ = WithdrawReleaseAsync(release) },
                new NotificationAction { Label = Lang.Get("lang.kitopia.cancel") }
            ]
        });
    }

    private async Task ConfirmWithdrawAsync(IPromptService prompt, Avalonia.Controls.Window owner,
        string title, string body, ScenarioRelease release)
    {
        if (await prompt.ConfirmAsync(owner, new ConfirmationRequest
            {
                Title = title,
                Body = body,
                ConfirmLabel = Lang.Get("lang.kitopia.withdraw"),
                CancelLabel = Lang.Get("lang.kitopia.cancel")
            }))
        {
            await WithdrawReleaseAsync(release);
        }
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
}
