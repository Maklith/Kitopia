using Kitopia.Desktop.Features.Services.Updates;
using Kitopia.Feature.Localization;
using PluginCore;

namespace KitopiaTest.Services;

[TestClass]
public sealed class ReleaseNotesStoreTests
{
    private string _tempDir = null!;
    private string _storePath = null!;

    [TestInitialize]
    public void Setup()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"kitopia-release-notes-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _storePath = Path.Combine(_tempDir, "release_notes.json");
    }

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [TestMethod]
    public void FreshInstall_RecordsCurrentVersionWithoutShowingDialog()
    {
        var store = new ReleaseNotesStore(_storePath);

        Assert.IsNull(store.PromotePendingForCurrentVersion("1.8.0"));
        Assert.IsNull(store.GetCurrent("1.8.0"));
        Assert.IsNull(store.PromotePendingForCurrentVersion("1.8.0"));
    }

    [TestMethod]
    public void UpgradeWithPendingNotes_PromotesOnceAndKeepsNotesForManualView()
    {
        var store = new ReleaseNotesStore(_storePath);
        var publishedAt = new DateTimeOffset(2026, 12, 23, 10, 0, 0, TimeSpan.Zero);

        Assert.IsNull(store.PromotePendingForCurrentVersion("1.7.0"));
        store.SavePending("v1.8.0", "## 中文说明\n- 修复问题", "## English\n- Fix", publishedAt);

        var shown = store.PromotePendingForCurrentVersion("1.8.0");
        Assert.IsNotNull(shown);
        Assert.AreEqual("1.8.0", shown.Version);
        Assert.AreEqual("## 中文说明\n- 修复问题", shown.Markdown);
        Assert.AreEqual("## English\n- Fix", shown.OriginalMarkdown);
        Assert.AreEqual(publishedAt, shown.PublishedAt);

        // Before MarkVersionSeen is called, restarting still surfaces the promoted notes.
        var shownAgain = store.PromotePendingForCurrentVersion("1.8.0.0");
        Assert.IsNotNull(shownAgain);

        store.MarkVersionSeen("1.8.0");

        Assert.IsNull(store.PromotePendingForCurrentVersion("1.8.0"));
        var current = store.GetCurrent("1.8.0");
        Assert.IsNotNull(current);
        Assert.AreEqual("## 中文说明\n- 修复问题", current.Markdown);
    }

    [TestMethod]
    public void ManualUpgradeWithoutPendingNotes_DoesNotShowEmptyWindowAndClearsStaleNotes()
    {
        var store = new ReleaseNotesStore(_storePath);

        Assert.IsNull(store.PromotePendingForCurrentVersion("1.7.0"));
        store.SavePending("1.8.0", "## v1.8.0");
        Assert.IsNotNull(store.PromotePendingForCurrentVersion("1.8.0"));
        store.MarkVersionSeen("1.8.0");

        Assert.IsNull(store.PromotePendingForCurrentVersion("1.9.0"));
        Assert.IsNull(store.GetCurrent("1.8.0"));
        Assert.IsNull(store.GetCurrent("1.9.0"));
    }

    [TestMethod]
    public void Downgrade_DoesNotShowPopupOrOverwriteSeenVersion()
    {
        var store = new ReleaseNotesStore(_storePath);

        Assert.IsNull(store.PromotePendingForCurrentVersion("2.0.0"));
        store.SavePending("1.9.0", "older notes");

        Assert.IsNull(store.PromotePendingForCurrentVersion("1.9.0"));
    }

    [TestMethod]
    public void UpdateCurrentTranslation_PersistsTranslatedTextAndPreservesOriginal()
    {
        var store = new ReleaseNotesStore(_storePath);

        Assert.IsNull(store.PromotePendingForCurrentVersion("1.7.0"));
        store.SavePending("1.8.0", "## English\n* Improve search");
        Assert.IsNotNull(store.PromotePendingForCurrentVersion("1.8.0"));

        store.UpdateCurrentTranslation("1.8.0", "## 中文\n* 优化搜索");

        var current = store.GetCurrent("1.8.0");
        Assert.IsNotNull(current);
        Assert.AreEqual("## 中文\n* 优化搜索", current.Markdown);
        Assert.AreEqual("## English\n* Improve search", current.OriginalMarkdown);
    }

    [TestMethod]
    public void CorruptStateFile_RecoversSafelyWithoutThrowing()
    {
        File.WriteAllText(_storePath, "{not-valid-json");
        var store = new ReleaseNotesStore(_storePath);

        Assert.IsNull(store.PromotePendingForCurrentVersion("1.8.0"));
        Assert.IsNull(store.GetCurrent("1.8.0"));
    }

    [TestMethod]
    public void DialogViewModel_ToggleOriginal_SwitchesBetweenTranslatedAndOriginal()
    {
        var vm = new ReleaseNotesDialogViewModel(
            "Kitopia",
            "1.8.0",
            "## 原始英文",
            showUpdateActions: true,
            offerSilentUpdate: true);

        Assert.AreEqual("## 原始英文", vm.Markdown);
        Assert.IsFalse(vm.HasTranslationToggle);

        vm.ApplyTranslation("## 译文");
        Assert.IsTrue(vm.HasTranslationToggle);
        Assert.AreEqual("## 译文", vm.Markdown);
        Assert.AreEqual("## 译文", vm.BestAvailableMarkdown);

        vm.ToggleOriginalCommand.Execute(null);
        Assert.IsTrue(vm.IsShowingOriginal);
        Assert.AreEqual("## 原始英文", vm.Markdown);

        vm.ToggleOriginalCommand.Execute(null);
        Assert.IsFalse(vm.IsShowingOriginal);
        Assert.AreEqual("## 译文", vm.Markdown);
    }

    [TestMethod]
    public void PrereleaseUpgrade_UsesSemanticPrecedence()
    {
        var store = new ReleaseNotesStore(_storePath);
        Assert.IsNull(store.PromotePendingForCurrentVersion("1.8.0-beta.2"));

        store.SavePending("v1.8.0-beta.10", "## beta.10");
        var beta10 = store.PromotePendingForCurrentVersion("1.8.0-beta.10");
        Assert.IsNotNull(beta10);
        Assert.AreEqual("## beta.10", beta10.Markdown);
        store.MarkVersionSeen("1.8.0-beta.10");

        store.SavePending("1.8.0", "## stable");
        var stable = store.PromotePendingForCurrentVersion("1.8.0");
        Assert.IsNotNull(stable);
        Assert.AreEqual("## stable", stable.Markdown);
    }

    [TestMethod]
    public void SavePending_IgnoresInvalidOrWhitespaceAndDeduplicatesIdenticalOriginal()
    {
        var store = new ReleaseNotesStore(_storePath);
        Assert.IsNull(store.PromotePendingForCurrentVersion("1.0.0"));

        store.SavePending("invalid", "notes");
        store.SavePending("1.1.0", "   ");
        Assert.IsNull(store.PromotePendingForCurrentVersion("1.1.0"));

        store.SavePending("1.2.0", "same notes", "same notes");
        var promoted = store.PromotePendingForCurrentVersion("1.2.0");
        Assert.IsNotNull(promoted);
        Assert.AreEqual("same notes", promoted.Markdown);
        Assert.IsNull(promoted.OriginalMarkdown);
    }

    [TestMethod]
    public void SameVersionRestart_ClearsStaleOlderPendingNotes()
    {
        var store = new ReleaseNotesStore(_storePath);
        Assert.IsNull(store.PromotePendingForCurrentVersion("1.8.0"));

        store.SavePending("1.7.0", "old");
        Assert.IsNull(store.PromotePendingForCurrentVersion("1.8.0"));
        Assert.DoesNotContain("\"old\"", File.ReadAllText(_storePath), StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task DialogViewModel_StartTranslationAsync_TransitionsCallbacksAndCancellation()
    {
        var vm = new ReleaseNotesDialogViewModel("Kitopia", "1.8.0", "## English notes");
        string? callbackText = null;
        var states = new List<bool>();
        vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(ReleaseNotesDialogViewModel.IsTranslating))
                states.Add(vm.IsTranslating);
        };

        await vm.StartTranslationAsync(
            new StubTranslationService("## 中文说明"),
            configuredLanguage: "zh-CN",
            onTranslated: text =>
            {
                callbackText = text;
                throw new InvalidOperationException("Simulated persistence error");
            });

        CollectionAssert.AreEqual(new[] { true, false }, states);
        Assert.AreEqual("## 中文说明", callbackText);
        Assert.AreEqual("## 中文说明", vm.Markdown);
        Assert.IsTrue(vm.HasTranslationToggle);

        // Already translated: should skip subsequent translation calls.
        var skippedService = new StubTranslationService("should not be used");
        await vm.StartTranslationAsync(skippedService, configuredLanguage: "zh-CN");
        Assert.AreEqual(0, skippedService.CallCount);

        // Cancelled translation keeps original notes without throwing.
        var cancelledVm = new ReleaseNotesDialogViewModel("Kitopia", "1.8.0", "## Original");
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await cancelledVm.StartTranslationAsync(
            new StubTranslationService("## Ignored"),
            configuredLanguage: "zh-CN",
            cancellationToken: cts.Token);
        Assert.AreEqual("## Original", cancelledVm.Markdown);
        Assert.IsFalse(cancelledVm.IsTranslating);
        Assert.IsFalse(cancelledVm.TranslationFailed);
    }

    [TestMethod]
    public async Task DialogViewModel_TranslationTimeoutAndFailure_ShowsErrorAndRetrySucceeds()
    {
        Assert.AreEqual(TimeSpan.FromSeconds(120), ReleaseNotesDialogViewModel.DefaultTranslationTimeout);

        var attempts = 0;
        var retryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retryRelease = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new SequenceTranslationService(async (_, token) =>
        {
            var current = Interlocked.Increment(ref attempts);
            if (current == 1)
            {
                await Task.Delay(TimeSpan.FromSeconds(5), token);
                return "## Late";
            }

            retryStarted.TrySetResult();
            return await retryRelease.Task.WaitAsync(token);
        });

        var vm = new ReleaseNotesDialogViewModel("Kitopia", "1.8.0", "## Original");
        var sawDualActiveState = false;
        vm.PropertyChanged += (_, _) =>
        {
            if (vm.IsTranslating && vm.TranslationFailed)
            {
                sawDualActiveState = true;
            }
        };

        await vm.StartTranslationAsync(service, configuredLanguage: "zh-CN", timeout: TimeSpan.FromMilliseconds(40));

        Assert.IsFalse(sawDualActiveState);
        Assert.IsTrue(vm.TranslationFailed);
        Assert.IsTrue(vm.ShowStatusBar);
        Assert.AreEqual(Lang.Get("lang.kitopia.release_notes_translation_timed_out"), vm.TranslationErrorMessage);
        Assert.AreEqual("## Original", vm.Markdown);
        Assert.IsFalse(vm.IsTranslating);

        var retryTask = vm.RetryTranslationCommand.ExecuteAsync(null);
        await retryStarted.Task;

        Assert.IsFalse(vm.TranslationFailed);
        Assert.IsNull(vm.TranslationErrorMessage);
        Assert.IsTrue(vm.IsTranslating);

        // Concurrent call while retrying must be ignored.
        await vm.StartTranslationAsync(service, configuredLanguage: "zh-CN");
        Assert.AreEqual(2, attempts);

        retryRelease.SetResult("## 重试成功");
        await retryTask;

        Assert.IsFalse(sawDualActiveState);
        Assert.IsFalse(vm.TranslationFailed);
        Assert.IsNull(vm.TranslationErrorMessage);
        Assert.AreEqual("## 重试成功", vm.Markdown);
        Assert.IsTrue(vm.HasTranslationToggle);

        vm.ToggleOriginalCommand.Execute(null);
        Assert.AreEqual("## Original", vm.Markdown);
        vm.ToggleOriginalCommand.Execute(null);
        Assert.AreEqual("## 重试成功", vm.Markdown);

        var failingVm = new ReleaseNotesDialogViewModel("Kitopia", "1.8.0", "## Original");
        await failingVm.StartTranslationAsync(
            new SequenceTranslationService((_, _) => throw new HttpRequestException("504 Gateway Time-out")),
            configuredLanguage: "zh-CN");

        Assert.IsTrue(failingVm.TranslationFailed);
        Assert.IsNotNull(failingVm.TranslationErrorMessage);
        StringAssert.Contains(failingVm.TranslationErrorMessage, "504");
        Assert.AreNotEqual(Lang.Get("lang.kitopia.release_notes_translation_timed_out"),
            failingVm.TranslationErrorMessage);
        Assert.AreEqual("## Original", failingVm.Markdown);
    }

    [TestMethod]
    public async Task DialogViewModel_InFlightCancelAndUnchangedResponses_DoNotReportFailure()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource();
        var cancelVm = new ReleaseNotesDialogViewModel("Kitopia", "1.8.0", "## Original");
        var cancelTask = cancelVm.StartTranslationAsync(
            new SequenceTranslationService(async (_, token) =>
            {
                entered.TrySetResult();
                await Task.Delay(TimeSpan.FromSeconds(5), token);
                return "## Late";
            }),
            configuredLanguage: "zh-CN",
            cancellationToken: cts.Token);

        await entered.Task;
        cts.Cancel();
        await cancelTask;

        Assert.IsFalse(cancelVm.IsTranslating);
        Assert.IsFalse(cancelVm.TranslationFailed);
        Assert.IsNull(cancelVm.TranslationErrorMessage);
        Assert.AreEqual("## Original", cancelVm.Markdown);

        foreach (var response in new[] { "", "   ", "## Original" })
        {
            var vm = new ReleaseNotesDialogViewModel("Kitopia", "1.8.0", "## Original");
            await vm.StartTranslationAsync(new StubTranslationService(response), configuredLanguage: "zh-CN");

            Assert.IsFalse(vm.IsTranslating);
            Assert.IsFalse(vm.TranslationFailed);
            Assert.IsNull(vm.TranslationErrorMessage);
            Assert.IsFalse(vm.HasTranslationToggle);
            Assert.AreEqual("## Original", vm.Markdown);
        }
    }

    private sealed class SequenceTranslationService(Func<string, CancellationToken, Task<string>> handler)
        : ITranslationService
    {
        public Task<string> TranslateAsync(
            string text,
            TranslationSourceLanguage sourceLanguage = TranslationSourceLanguage.Auto,
            TranslationTargetLanguage targetLanguage = TranslationTargetLanguage.SimplifiedChinese,
            CancellationToken cancellationToken = default)
            => handler(text, cancellationToken);
    }

    private sealed class StubTranslationService(string result) : ITranslationService
    {
        public int CallCount { get; private set; }

        public Task<string> TranslateAsync(
            string text,
            TranslationSourceLanguage sourceLanguage = TranslationSourceLanguage.Auto,
            TranslationTargetLanguage targetLanguage = TranslationTargetLanguage.SimplifiedChinese,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(result);
        }
    }
}
