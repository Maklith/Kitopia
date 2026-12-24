using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Irihi.Avalonia.Shared.Contracts;
using Kitopia.Desktop.Features.Translation;
using Kitopia.Feature.Localization;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using Serilog;

namespace Kitopia.Desktop.Features.Services.Updates;

public enum UpdatePromptChoice
{
    None,
    InstallOnce,
    Cancel,
    AllowSilent
}

public sealed partial class ReleaseNotesDialogViewModel : ObservableObject, IDialogContext
{
    private static readonly ILogger Logger = LogManager.Logger.ForContext<ReleaseNotesDialogViewModel>();

    public static readonly TimeSpan DefaultTranslationTimeout = TimeSpan.FromSeconds(120);

    private readonly Action<UpdatePromptChoice>? _onChoice;
    private readonly string _rawOriginalMarkdown;
    private volatile string? _translatedMarkdown;
    private int _translationInFlight;
    private int _translationRunId;
    private ITranslationService? _lastTranslationService;
    private string? _lastConfiguredLanguage;
    private CultureInfo? _lastFallbackCulture;
    private Action<string>? _lastOnTranslated;
    private CancellationToken _lastCallerToken;
    private TimeSpan? _lastTimeout;

    [ObservableProperty] private string _title;
    [ObservableProperty] private string _versionText;
    [ObservableProperty] private string? _publishedAtText;
    [ObservableProperty] private string _markdown;
    [ObservableProperty] private bool _isTranslating;
    [ObservableProperty] private bool _translationFailed;
    [ObservableProperty] private string? _translationErrorMessage;
    [ObservableProperty] private bool _isShowingOriginal;
    [ObservableProperty] private bool _hasTranslationToggle;

    public bool ShowUpdateActions { get; }
    public bool OfferSilentUpdate { get; }
    public bool HasPublishedAt => !string.IsNullOrWhiteSpace(PublishedAtText);
    public bool ShowCloseOnlyFooter => !ShowUpdateActions;
    public bool ShowStatusBar => IsTranslating || TranslationFailed || HasTranslationToggle;

    public string OriginalMarkdown => _rawOriginalMarkdown;
    public string BestAvailableMarkdown => !string.IsNullOrWhiteSpace(_translatedMarkdown)
        ? _translatedMarkdown!
        : _rawOriginalMarkdown;

    public string ToggleLanguageButtonText => IsShowingOriginal
        ? Lang.Get("lang.kitopia.show_translation")
        : Lang.Get("lang.kitopia.show_original");

    public event EventHandler<object?>? RequestClose;

    public ReleaseNotesDialogViewModel(
        string title,
        string version,
        string? markdown,
        string? originalMarkdown = null,
        DateTimeOffset? publishedAt = null,
        bool showUpdateActions = false,
        bool offerSilentUpdate = false,
        Action<UpdatePromptChoice>? onChoice = null)
    {
        _title = title;
        var cleanVersion = version.TrimStart('v', 'V');
        _versionText = string.IsNullOrWhiteSpace(cleanVersion) ? string.Empty : $"v{cleanVersion}";
        _publishedAtText = publishedAt is { } value && value != default
            ? value.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture)
            : null;
        ShowUpdateActions = showUpdateActions;
        OfferSilentUpdate = showUpdateActions && offerSilentUpdate;
        _onChoice = onChoice;

        var fallback = Lang.Get("lang.kitopia.no_release_notes");
        var display = string.IsNullOrWhiteSpace(markdown) ? fallback : markdown;
        if (!string.IsNullOrWhiteSpace(originalMarkdown) &&
            !string.Equals(originalMarkdown, display, StringComparison.Ordinal))
        {
            _rawOriginalMarkdown = originalMarkdown;
            _translatedMarkdown = display;
            _hasTranslationToggle = true;
        }
        else
        {
            _rawOriginalMarkdown = display;
        }

        _markdown = display;
    }

    public bool HasDisplayableOriginalNotes =>
        !string.IsNullOrWhiteSpace(_rawOriginalMarkdown) &&
        !string.Equals(_rawOriginalMarkdown, Lang.Get("lang.kitopia.no_release_notes"), StringComparison.Ordinal);

    partial void OnIsTranslatingChanged(bool value) => OnPropertyChanged(nameof(ShowStatusBar));

    partial void OnTranslationFailedChanged(bool value) => OnPropertyChanged(nameof(ShowStatusBar));

    partial void OnHasTranslationToggleChanged(bool value) => OnPropertyChanged(nameof(ShowStatusBar));

    partial void OnIsShowingOriginalChanged(bool value) => OnPropertyChanged(nameof(ToggleLanguageButtonText));

    public Task StartTranslationAsync(
        ITranslationService? translationService = null,
        string? configuredLanguage = null,
        CultureInfo? fallbackCulture = null,
        Action<string>? onTranslated = null,
        CancellationToken cancellationToken = default,
        TimeSpan? timeout = null)
    {
        if (_translatedMarkdown is not null || !HasDisplayableOriginalNotes || cancellationToken.IsCancellationRequested)
        {
            return Task.CompletedTask;
        }

        translationService ??= ServiceManager.Services?.GetService<ITranslationService>();
        if (translationService is null)
        {
            return Task.CompletedTask;
        }

        if (Interlocked.CompareExchange(ref _translationInFlight, 1, 0) != 0)
        {
            return Task.CompletedTask;
        }

        var runId = Interlocked.Increment(ref _translationRunId);
        _lastTranslationService = translationService;
        _lastConfiguredLanguage = configuredLanguage;
        _lastFallbackCulture = fallbackCulture;
        _lastOnTranslated = onTranslated;
        _lastCallerToken = cancellationToken;
        _lastTimeout = timeout;

        PostOrRun(() =>
        {
            if (Volatile.Read(ref _translationRunId) != runId)
            {
                return;
            }

            TranslationFailed = false;
            TranslationErrorMessage = null;
            IsTranslating = true;
        });
        return RunTranslationAsync(translationService, configuredLanguage, fallbackCulture, onTranslated,
            cancellationToken, timeout ?? DefaultTranslationTimeout, runId);
    }

    private async Task RunTranslationAsync(
        ITranslationService translationService,
        string? configuredLanguage,
        CultureInfo? fallbackCulture,
        Action<string>? onTranslated,
        CancellationToken cancellationToken,
        TimeSpan timeout,
        int runId)
    {
        string? errorMessage = null;
        try
        {
            var result = await TryTranslateMarkdownAsync(
                _rawOriginalMarkdown,
                translationService,
                configuredLanguage,
                fallbackCulture,
                cancellationToken,
                timeout).ConfigureAwait(false);

            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            if (result.TimedOut)
            {
                errorMessage = Lang.Get("lang.kitopia.release_notes_translation_timed_out");
                return;
            }

            if (result.ErrorMessage is not null)
            {
                errorMessage = Lang.Format("lang.kitopia.release_notes_translation_failed_value",
                    result.ErrorMessage);
                return;
            }

            if (!string.IsNullOrWhiteSpace(result.Text) &&
                !string.Equals(result.Text, _rawOriginalMarkdown, StringComparison.Ordinal))
            {
                ApplyTranslation(result.Text);
                try
                {
                    onTranslated?.Invoke(result.Text);
                }
                catch (Exception ex)
                {
                    Logger.Warning(ex, "Failed to handle translated release notes callback.");
                }
            }
        }
        finally
        {
            Volatile.Write(ref _translationInFlight, 0);
            PostOrRun(() =>
            {
                if (Volatile.Read(ref _translationRunId) != runId)
                {
                    return;
                }

                IsTranslating = false;
                if (errorMessage is not null)
                {
                    TranslationErrorMessage = errorMessage;
                    TranslationFailed = true;
                }
            });
        }
    }

    public void ApplyTranslation(string translated)
    {
        if (string.IsNullOrWhiteSpace(translated) ||
            string.Equals(translated, _rawOriginalMarkdown, StringComparison.Ordinal))
        {
            return;
        }

        _translatedMarkdown = translated;
        PostOrRun(() =>
        {
            TranslationFailed = false;
            TranslationErrorMessage = null;
            HasTranslationToggle = true;
            if (!IsShowingOriginal)
            {
                Markdown = translated;
            }
        });
    }

    public static async Task<string?> TranslateMarkdownAsync(
        string? releaseNotes,
        ITranslationService? translationService = null,
        string? configuredLanguage = null,
        CultureInfo? fallbackCulture = null,
        CancellationToken cancellationToken = default,
        TimeSpan? timeout = null)
    {
        if (string.IsNullOrWhiteSpace(releaseNotes))
        {
            return releaseNotes;
        }

        translationService ??= ServiceManager.Services?.GetService<ITranslationService>();
        if (translationService is null)
        {
            return releaseNotes;
        }

        var result = await TryTranslateMarkdownAsync(
            releaseNotes,
            translationService,
            configuredLanguage,
            fallbackCulture,
            cancellationToken,
            timeout ?? DefaultTranslationTimeout).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(result.Text) ? releaseNotes : result.Text;
    }

    private static async Task<(string? Text, bool TimedOut, string? ErrorMessage)> TryTranslateMarkdownAsync(
        string releaseNotes,
        ITranslationService translationService,
        string? configuredLanguage,
        CultureInfo? fallbackCulture,
        CancellationToken cancellationToken,
        TimeSpan timeout)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);
        try
        {
            var targetLanguage = TranslationLanguageResolver.ResolveTargetLanguageOrDefault(
                configuredLanguage, fallbackCulture);
            var translated = await translationService.TranslateAsync(
                releaseNotes,
                TranslationSourceLanguage.Auto,
                targetLanguage,
                cts.Token).ConfigureAwait(false);

            return (string.IsNullOrWhiteSpace(translated) ? releaseNotes : translated, false, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return (releaseNotes, false, null);
        }
        catch (OperationCanceledException ex) when (cts.IsCancellationRequested)
        {
            Logger.Warning(ex, "Translating release notes timed out after {TimeoutSeconds}s.", timeout.TotalSeconds);
            return (releaseNotes, true, null);
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to translate release notes to current language.");
            return (releaseNotes, false, ex.Message);
        }
    }

    [RelayCommand]
    private Task RetryTranslation()
    {
        return StartTranslationAsync(
            _lastTranslationService,
            _lastConfiguredLanguage,
            _lastFallbackCulture,
            _lastOnTranslated,
            _lastCallerToken,
            _lastTimeout);
    }

    [RelayCommand]
    private void ToggleOriginal()
    {
        if (!HasTranslationToggle || _translatedMarkdown is null)
        {
            return;
        }

        IsShowingOriginal = !IsShowingOriginal;
        Markdown = IsShowingOriginal ? _rawOriginalMarkdown : _translatedMarkdown;
    }

    [RelayCommand]
    private void DownloadAndUpdate()
    {
        _onChoice?.Invoke(UpdatePromptChoice.InstallOnce);
        Close();
    }

    [RelayCommand]
    private void CancelUpdate()
    {
        _onChoice?.Invoke(UpdatePromptChoice.Cancel);
        Close();
    }

    [RelayCommand]
    private void AllowSilentUpdate()
    {
        _onChoice?.Invoke(UpdatePromptChoice.AllowSilent);
        Close();
    }

    [RelayCommand]
    public void Close()
    {
        PostOrRun(() => RequestClose?.Invoke(this, null));
    }

    private static void PostOrRun(Action action)
    {
        if (Avalonia.Application.Current is null || Dispatcher.UIThread.CheckAccess())
        {
            action();
        }
        else
        {
            Dispatcher.UIThread.Post(action);
        }
    }
}
