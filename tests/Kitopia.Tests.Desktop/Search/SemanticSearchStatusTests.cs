using System.Reflection;
using System.Threading.Channels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Kitopia.Desktop.Features.Indexing;
using Kitopia.Desktop.Features.Search;
using Kitopia.Desktop.Features.Search.ViewModels;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.Services.Plugin;
using Kitopia.Desktop.Features.ViewModel.Pages;
using Kitopia.Desktop.Windows;
using Kitopia.Feature.Localization;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.Config;
using PluginCore.Notifications;

namespace KitopiaTest.Search;

[TestClass]
[DoNotParallelize]
public sealed class SemanticSearchStatusTests
{
    [TestMethod]
    [DataRow("complete")]
    [DataRow("fail")]
    [DataRow("cancel")]
    public async Task ToSearch_SemanticSearchEnds_HidesIndicator(string outcome)
    {
        await RunSearchTestAsync(async (model, index, view) =>
        {
            var result = new TaskCompletionSource<IReadOnlyList<SearchIndexResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
            index.Search = (_, _) => result.Task;
            var transitions = Channel.CreateUnbounded<bool>();
            model.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName != nameof(model.IsSemanticSearching)) return;
                Assert.IsTrue(Dispatcher.UIThread.CheckAccess());
                transitions.Writer.TryWrite(model.IsSemanticSearching);
            };

            model.Search = "first";
            Assert.IsFalse(model.IsSemanticSearching);
            await index.Started.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsTrue(await transitions.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
            Dispatcher.UIThread.RunJobs();
            var indicator = view.FindControl<Border>("SemanticSearchIndicator")!;
            var progress = view.FindControl<ProgressBar>("SemanticSearchProgress")!;
            Assert.IsTrue(indicator.IsVisible);
            Assert.IsTrue(progress.IsIndeterminate);
            Assert.AreEqual("Lexical result", model.Items.Single().ItemDisplayName);

            if (outcome == "complete")
            {
                var window = (Window)TopLevel.GetTopLevel(indicator)!;
                foreach (var language in new[] { "zh-CN", "en-US" })
                foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
                {
                    Lang.Current.UseLanguage(language);
                    Application.Current!.RequestedThemeVariant = theme;
                    window.RequestedThemeVariant = theme;
                    Dispatcher.UIThread.RunJobs();
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    Assert.IsGreaterThan(0, indicator.Bounds.Width);
                    Assert.IsGreaterThan(0, progress.Bounds.Width);
                }
                result.SetResult(index.PinyinResults);
            }
            else if (outcome == "fail")
            {
                result.SetException(new InvalidOperationException("Search failure"));
            }
            else
            {
                result.SetCanceled();
            }

            Assert.IsFalse(await transitions.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
            Dispatcher.UIThread.RunJobs();
            Assert.IsFalse(indicator.IsVisible);
            Assert.IsFalse(progress.IsIndeterminate);
        });
    }

    [TestMethod]
    [DataRow("complete")]
    [DataRow("fail")]
    [DataRow("cancel")]
    [DataRow("match")]
    public async Task ToSearch_NoLexicalMatches_ShowsOrdinaryActionsWhileSemanticSearchIsPending(string outcome)
    {
        await RunSearchTestAsync(async (model, index, view) =>
        {
            index.PinyinResults = [];
            var result = new TaskCompletionSource<IReadOnlyList<SearchIndexResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
            index.Search = (_, _) => result.Task;
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            model.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(model.IsSemanticSearching) && !model.IsSemanticSearching)
                    completed.TrySetResult();
            };

            model.Search = "unmatched query";
            try
            {
                await index.Started.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                Dispatcher.UIThread.RunJobs();
                Assert.IsFalse(result.Task.IsCompleted);
                Assert.HasCount(2, model.Items);
                Assert.IsTrue(model.Items.Any(item => item.FileType == FileType.便签));
                Assert.IsTrue(model.Items.Any(item => item.FileType == FileType.URL));
                Assert.HasCount(2, view.FindControl<ListBox>("dataGrid")!.Items);

                if (outcome == "complete") result.SetResult([]);
                else if (outcome == "match") result.SetResult([new(new SearchEntry
                {
                    OnlyKey = "unmatched query", DisplayName = "Semantic match", FileType = FileType.文件
                }, 1, null)]);
                else if (outcome == "fail") result.SetException(new InvalidOperationException("Search failure"));
                else result.SetCanceled();
                await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Dispatcher.UIThread.RunJobs();
                if (outcome == "match")
                {
                    Assert.AreEqual("Semantic match", model.Items.Single().ItemDisplayName);
                    Assert.AreEqual(FileType.文件, model.Items.Single().FileType);
                }
                else Assert.HasCount(2, model.Items);
            }
            finally
            {
                result.TrySetCanceled();
            }
        });
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(9)]
    [DataRow(12)]
    public async Task ToSearch_LexicalMatches_ApplicationsAndFilesAppearBeforeSemanticResults(int applicationCount)
    {
        await RunSearchTestAsync(async (model, index, view) =>
        {
            index.PinyinResults = [.. Enumerable.Range(0, applicationCount).Select(number =>
                new SearchIndexResult(new SearchEntry
                {
                    OnlyKey = $@"C:\Apps\Application{number}.exe",
                    DisplayName = $"Application {number}",
                    FileType = FileType.应用程序
                }, 1, null)), new(new SearchEntry
                {
                    OnlyKey = @"C:\Reports\application.txt", DisplayName = "Application report", FileType = FileType.文件
                }, 0.5, null)];
            var result = new TaskCompletionSource<IReadOnlyList<SearchIndexResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
            index.Search = (_, _) => result.Task;
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var lexicalPublished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            model.ItemsViewList.CollectionChanged += (_, _) =>
            {
                if (model.Items.Count == applicationCount + 1)
                    lexicalPublished.TrySetResult();
                if (model.Items.Count == applicationCount + 2)
                    completed.TrySetResult();
            };

            model.Search = "application";
            try
            {
                await lexicalPublished.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Dispatcher.UIThread.RunJobs();
                Assert.IsFalse(result.Task.IsCompleted);
                Assert.HasCount(applicationCount + 1, model.Items);
                Assert.IsTrue(model.Items.Any(item => item.OnlyKey == @"C:\Reports\application.txt"));
                var list = view.FindControl<ListBox>("dataGrid")!;
                Assert.HasCount(applicationCount + 1, list.Items);
                Assert.IsFalse(model.IsPreviewMode);
                list.SelectedItem = model.Items[0];
                Assert.AreSame(model.Items[0], model.SelectedItem);

                if (applicationCount + 1 >= 10)
                {
                    Assert.IsFalse(model.IsSemanticSearching);
                    Assert.IsFalse(index.Started.Reader.TryRead(out _));
                    return;
                }
                await index.Started.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                Assert.AreSame(index.PinyinResults, index.PreparedPinyinResults);

                result.SetResult([.. index.PinyinResults, new(new SearchEntry
                {
                    OnlyKey = "https://example.com/later", DisplayName = "Later result", FileType = FileType.URL
                }, 0.1, null)]);
                await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Dispatcher.UIThread.RunJobs();
                Assert.HasCount(applicationCount + 2, model.Items);
            }
            finally
            {
                result.TrySetCanceled();
            }
        });
    }

    [TestMethod]
    [DataRow(FileType.应用程序, false, true)]
    [DataRow(FileType.文件, false, true)]
    [DataRow(FileType.文件, true, true)]
    [DataRow(FileType.URL, false, true)]
    [DataRow(FileType.应用程序, false, false)]
    [DataRow(FileType.文件, true, false)]
    public async Task ToSearch_SemanticResultsReorderMatches_PreservesSelectedRowAndDisplayMode(FileType selectedType, bool preview, bool focusRow)
    {
        await RunSearchTestAsync(async (model, index, view) =>
        {
            index.PinyinResults =
            [
                new(new SearchEntry { OnlyKey = @"C:\Apps\app.exe", DisplayName = "App", FileType = FileType.应用程序 }, 1, null),
                new(new SearchEntry { OnlyKey = @"C:\Reports\first.txt", DisplayName = "First file", FileType = FileType.文件 }, 0.9, null),
                new(new SearchEntry { OnlyKey = @"C:\Reports\chosen.txt", DisplayName = "Chosen file", FileType = FileType.文件 }, 0.8, null)
            ];
            var result = new TaskCompletionSource<IReadOnlyList<SearchIndexResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
            index.Search = (_, _) => result.Task;
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            model.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(model.IsSemanticSearching) && !model.IsSemanticSearching)
                    completed.TrySetResult();
            };

            model.Search = "report";
            try
            {
                await index.Started.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                Dispatcher.UIThread.RunJobs();
                if (preview) model.TogglePreviewModeCommand.Execute(null);
                var list = view.FindControl<ListBox>("dataGrid")!;
                SearchViewItem? inputAction = null;
                if (selectedType == FileType.URL)
                {
                    inputAction = new SearchViewItem { OnlyKey = "https://example.com/action", ItemDisplayName = "Input action", FileType = FileType.URL };
                    model.Items.Insert(0, inputAction);
                }
                var selected = model.Items.Last(item => item.FileType == selectedType);
                list.SelectedItem = selected;
                Assert.AreSame(selected, model.SelectedItem);
                Assert.AreEqual(preview, model.IsPreviewMode);
                Dispatcher.UIThread.RunJobs();
                var selectedContainer = (ListBoxItem)list.ContainerFromIndex(model.Items.IndexOf(selected))!;
                Assert.IsNotNull(selectedContainer);
                Assert.IsTrue(selectedContainer.Focus());
                var input = view.FindControl<TextBox>("tx")!;
                if (!focusRow)
                {
                    Assert.IsTrue(input.Focus());
                    list.SelectedItem = selected;
                }
                var selectionChanges = new List<SearchViewItem?>();
                model.PropertyChanged += (_, args) =>
                {
                    if (args.PropertyName == nameof(model.SelectedItem)) selectionChanges.Add(model.SelectedItem);
                };

                result.SetResult([.. Enumerable.Range(0, 3).Select(number =>
                    new SearchIndexResult(new SearchEntry
                    {
                        OnlyKey = $@"C:\Reports\semantic{number}.txt", DisplayName = $"Semantic {number}", FileType = FileType.文件
                    }, 2, null)), .. index.PinyinResults.Reverse().Select((match, position) => match with { Weight = 1.5 - position * 0.1 })]);
                await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Dispatcher.UIThread.RunJobs();

                Assert.HasCount(inputAction is null ? 6 : 7, model.Items);
                Assert.AreEqual("Semantic 0", model.Items[inputAction is null ? 0 : 1].ItemDisplayName);
                CollectionAssert.AreEqual(index.PinyinResults.Reverse().Select(match => match.Source.OnlyKey).ToArray(),
                    model.Items.Skip(inputAction is null ? 3 : 4).Select(item => item.OnlyKey).ToArray());
                if (inputAction is not null) Assert.AreSame(inputAction, model.Items[0]);
                Assert.AreSame(selected, model.SelectedItem);
                Assert.AreSame(selected, list.SelectedItem);
                Assert.IsTrue(selectionChanges.All(item => item is null || ReferenceEquals(item, selected)));
                Assert.AreEqual(preview, model.IsPreviewMode);
                if (focusRow)
                {
                    var currentContainer = (ListBoxItem?)list.ContainerFromIndex(model.Items.IndexOf(selected));
                    Assert.IsNotNull(currentContainer);
                    Assert.IsTrue(currentContainer.IsFocused);
                }
                else Assert.IsTrue(input.IsFocused);
            }
            finally
            {
                result.TrySetCanceled();
            }
        });
    }

    [TestMethod]
    public async Task ToSearch_SemanticContextChangesWithoutReordering_PreservesSelectedRowAndListMode()
    {
        await RunSearchTestAsync(async (model, index, view) =>
        {
            index.PinyinResults = [new(new SearchEntry
            {
                OnlyKey = @"C:\Reports\chosen.txt", DisplayName = "Chosen file", FileType = FileType.文件
            }, 1, null)];
            var result = new TaskCompletionSource<IReadOnlyList<SearchIndexResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
            index.Search = (_, _) => result.Task;
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            model.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(model.IsSemanticSearching) && !model.IsSemanticSearching)
                    completed.TrySetResult();
            };

            model.Search = "report";
            try
            {
                await index.Started.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                Dispatcher.UIThread.RunJobs();
                var selected = model.Items.Single();
                var list = view.FindControl<ListBox>("dataGrid")!;
                list.SelectedItem = selected;
                Assert.IsFalse(model.IsPreviewMode);

                result.SetResult([index.PinyinResults[0] with { SemanticContentChunkIndex = 3 }]);
                await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Dispatcher.UIThread.RunJobs();

                Assert.AreSame(selected, model.Items.Single());
                Assert.AreSame(selected, model.SelectedItem);
                Assert.AreSame(selected, list.SelectedItem);
                Assert.IsFalse(model.IsPreviewMode);
            }
            finally
            {
                result.TrySetCanceled();
            }
        });
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ToSearch_SemanticResultsWithSameTypes_PreservesTypeFilterAndSelection(bool additionalFile)
    {
        await RunSearchTestAsync(async (model, index, view) =>
        {
            index.PinyinResults =
            [
                new(new SearchEntry { OnlyKey = @"C:\Apps\app.exe", DisplayName = "App", FileType = FileType.应用程序 }, 1, null),
                new(new SearchEntry { OnlyKey = @"C:\Reports\chosen.txt", DisplayName = "Chosen file", FileType = FileType.文件 }, 0.9, null)
            ];
            var result = new TaskCompletionSource<IReadOnlyList<SearchIndexResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
            index.Search = (_, _) => result.Task;
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            model.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(model.IsSemanticSearching) && !model.IsSemanticSearching)
                    completed.TrySetResult();
            };
            model.Search = "report";
            try
            {
                await index.Started.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                Dispatcher.UIThread.RunJobs();
                var filter = model.FileTypes.Single(item => item.FileType == FileType.文件);
                filter.IsChecked = true;
                model.UpdateFilter();
                var selected = model.Items.Single(item => item.FileType == FileType.文件);
                view.FindControl<ListBox>("dataGrid")!.SelectedItem = selected;
                Assert.HasCount(1, model.ItemsViewList);

                result.SetResult(additionalFile
                    ? [new(new SearchEntry { OnlyKey = @"C:\Reports\other.txt", DisplayName = "Other file", FileType = FileType.文件 }, 2, null), .. index.PinyinResults]
                    : [index.PinyinResults[0], index.PinyinResults[1] with { SemanticContentChunkIndex = 2 }]);
                await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Dispatcher.UIThread.RunJobs();
                var contexts = (IReadOnlyDictionary<string, SearchResultContext>)typeof(SearchWindowViewModel)
                    .GetField("_resultContexts", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(model)!;
                Assert.HasCount(additionalFile ? 0 : 1, contexts);
                if (!additionalFile) Assert.AreEqual(2, contexts[selected.OnlyKey].SemanticContentChunkIndex);
                Assert.AreSame(filter, model.FileTypes.Single(item => item.FileType == FileType.文件));
                Assert.IsTrue(filter.IsChecked);
                Assert.HasCount(additionalFile ? 2 : 1, model.ItemsViewList);
                Assert.IsTrue(model.ItemsViewList.All(item => item.FileType == FileType.文件));
                Assert.AreSame(selected, model.SelectedItem);
            }
            finally
            {
                result.TrySetCanceled();
            }
        });
    }

    [TestMethod]
    public async Task ToSearch_PendingSemanticSearch_TracksPendingStateFromLexicalPassThroughCompletion()
    {
        await RunSearchTestAsync(async (model, index, _) =>
        {
            index.PinyinResults = [];
            var result = new TaskCompletionSource<IReadOnlyList<SearchIndexResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
            index.Search = (_, _) => result.Task;
            var pendingTransitions = Channel.CreateUnbounded<bool>();
            model.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(model.IsSemanticSearchPending))
                    pendingTransitions.Writer.TryWrite(model.IsSemanticSearchPending);
            };

            model.Search = "unmatched semantic query";
            try
            {
                Assert.IsTrue(await pendingTransitions.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.IsFalse(model.IsSemanticSearching);
                Dispatcher.UIThread.RunJobs();
                Assert.HasCount(2, model.Items);

                await index.Started.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                Assert.IsTrue(model.IsSemanticSearchPending);
                Assert.IsTrue(model.IsSemanticSearching);

                result.SetResult([new(new SearchEntry
                {
                    OnlyKey = @"C:\Reports\match.md", DisplayName = "Match", FileType = FileType.文件
                }, 1, null)]);
                Assert.IsFalse(await pendingTransitions.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.IsFalse(model.IsSemanticSearchPending);
                Assert.IsFalse(model.IsSemanticSearching);
            }
            finally
            {
                result.TrySetCanceled();
            }
        });
    }

    [TestMethod]
    public async Task IgnoreItem_DuringLexicalPass_DoesNotRepublishIgnoredMatch()
    {
        await RunSearchTestAsync(async (model, index, _) =>
        {
            ConfigManger.Config.enableSemanticSearch = false;
            index.PinyinResults = [new(new SearchEntry
            {
                OnlyKey = @"C:\Apps\report.exe", DisplayName = "Report", FileType = FileType.应用程序
            }, 1, null)];
            model.Search = "rep";
            await model.ActiveSearchTask.WaitAsync(TimeSpan.FromSeconds(5));
            var previous = model.Items.Single();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var release = new ManualResetEventSlim();
            index.BeforePinyinReturn = () =>
            {
                started.SetResult();
                Assert.IsTrue(release.Wait(TimeSpan.FromSeconds(10)));
            };
            model.Search = "report";
            try
            {
                await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                model.IgnoreItemCommand.Execute(previous);
                Assert.IsEmpty(model.Items);
            }
            finally { release.Set(); }
            await model.ActiveSearchTask.WaitAsync(TimeSpan.FromSeconds(5));
            Dispatcher.UIThread.RunJobs();
            Assert.IsEmpty(model.Items);
            Assert.IsNull(model.SelectedItem);
            Assert.IsEmpty(model.FileTypes);
            Assert.IsFalse(model.ShowFileTypeFilter);

            // A new query may still see the old index snapshot until maintenance finishes.
            index.BeforePinyinReturn = null;
            model.Search = "report again";
            await model.ActiveSearchTask.WaitAsync(TimeSpan.FromSeconds(5));
            Dispatcher.UIThread.RunJobs();
            CollectionAssert.AreEqual(new[] { FileType.便签, FileType.URL }, model.Items.Select(item => item.FileType).ToArray());
            Assert.AreSame(model.Items[0], model.SelectedItem);
            Assert.IsFalse(model.IsSemanticSearchPending);
            Assert.IsFalse(model.IsSemanticSearching);
        });
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task IgnoreItem_InFlightOrQueuedSemanticMerge_InvalidatesEntirePublication(bool queued)
    {
        await RunSearchTestAsync(async (model, index, view) =>
        {
            index.PinyinResults = [
                new(new SearchEntry { OnlyKey = @"C:\Apps\ignored.exe", DisplayName = "Ignored", FileType = FileType.应用程序 }, 1, null),
                new(new SearchEntry { OnlyKey = @"C:\Apps\keep.exe", DisplayName = "Keep", FileType = FileType.应用程序 }, 0.9, null)
            ];
            var result = new TaskCompletionSource<IReadOnlyList<SearchIndexResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
            index.Search = (_, _) => result.Task;
            model.Search = "application";
            try
            {
                var started = await index.Started.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                Dispatcher.UIThread.RunJobs();
                Assert.AreSame(index.PinyinResults, index.PreparedPinyinResults);
                var ignored = model.Items[0];
                var selected = model.Items[1];
                var list = view.FindControl<ListBox>("dataGrid")!;
                list.SelectedItem = selected;
                model.PinnedItems.Add(index.PinyinResults[0].Source.ToSearchViewItem());
                SearchIndexResult[] merged = [new(new SearchEntry
                {
                    OnlyKey = @"C:\Apps\later.exe", DisplayName = "Later", FileType = FileType.应用程序
                }, 2, null), .. index.PinyinResults];
                if (queued)
                {
                    // Hold the UI thread until the worker has posted both the merge and its cleanup.
                    result.SetResult(merged);
                    Assert.IsTrue(SpinWait.SpinUntil(() => model.ActiveSearchTask.IsCompleted, TimeSpan.FromSeconds(5)));
                }
                Assert.IsTrue(model.IsSemanticSearchPending);
                Assert.IsTrue(model.IsSemanticSearching);
                Assert.HasCount(2, model.Items);
                model.IgnoreItemCommand.Execute(ignored);
                Assert.IsTrue(started.Token.IsCancellationRequested);
                Assert.IsEmpty(model.PinnedItems);
                Assert.AreSame(selected, model.Items.Single());
                Assert.AreSame(selected, model.SelectedItem);
                Assert.IsFalse(model.IsSemanticSearchPending);
                Assert.IsFalse(model.IsSemanticSearching);

                if (!queued) result.SetResult(merged);
                await model.ActiveSearchTask.WaitAsync(TimeSpan.FromSeconds(5));
                Dispatcher.UIThread.RunJobs();
                Assert.AreSame(selected, model.Items.Single());
                Assert.AreSame(selected, model.SelectedItem);
                Assert.AreSame(selected, list.SelectedItem);
                Assert.IsFalse(model.IsSemanticSearchPending);
                Assert.IsFalse(model.IsSemanticSearching);

                model.Search = "application again";
                await model.ActiveSearchTask.WaitAsync(TimeSpan.FromSeconds(5));
                Dispatcher.UIThread.RunJobs();
                CollectionAssert.AreEqual(new[] { "Later", "Keep" }, model.Items.Select(item => item.ItemDisplayName).ToArray());
            }
            finally { result.TrySetCanceled(); }
        });
    }

    [TestMethod]
    public async Task ToSearch_QueryReplaced_OldCompletionDoesNotHideNewIndicatorOrRestoreClearedResults()
    {
        await RunSearchTestAsync(async (model, index, view) =>
        {
            var first = new TaskCompletionSource<IReadOnlyList<SearchIndexResult>>();
            var second = new TaskCompletionSource<IReadOnlyList<SearchIndexResult>>();
            index.Search = (query, _) => query == "first" ? first.Task : second.Task;
            var transitions = Channel.CreateUnbounded<bool>();
            model.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(model.IsSemanticSearching))
                    transitions.Writer.TryWrite(model.IsSemanticSearching);
            };

            model.Search = "first";
            var firstStarted = await index.Started.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsTrue(await transitions.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));

            model.Search = "second";
            Assert.IsTrue(firstStarted.Token.IsCancellationRequested);
            Assert.IsFalse(await transitions.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
            await index.Started.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsTrue(await transitions.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));

            // Inline continuations let RunJobs drain the old task's UI updates deterministically.
            first.SetResult([]);
            Dispatcher.UIThread.RunJobs();
            Assert.IsTrue(model.IsSemanticSearching);
            Assert.IsFalse(transitions.Reader.TryRead(out _));

            model.Search = string.Empty;
            Assert.IsFalse(model.IsSemanticSearching);
            Dispatcher.UIThread.RunJobs();
            second.SetResult(index.PinyinResults);
            Dispatcher.UIThread.RunJobs();
            Assert.IsFalse(model.IsSemanticSearching);
            Assert.HasCount(0, model.Items);
        });
    }

    private static async Task RunSearchTestAsync(Func<SearchWindowViewModel, SearchServiceProxy, SearchWindow, Task> test)
    {
        ReactiveUI.Builder.RxAppBuilder.CreateReactiveUIBuilder().WithPlatformServices().BuildApp();
        await HeadlessTest.RunAsync(async () =>
        {
            var originalConfigs = ConfigManger.Configs;
            var originalServices = ServiceManager.Services;
            var originalLanguage = Lang.Current.Language;
            var identifiers = PluginOverall.SearchWindowInputDataIdentifies.ToArray();
            var analyzers = PluginOverall.SearchWindowInputDataAnalyzers.ToArray();
            ConfigManger.Configs = new Dictionary<string, ConfigBase>
            {
                ["KitopiaConfig"] = new KitopiaConfig { useEverythingForIndexing = false, semanticSearchDebounceMilliseconds = 100 }
            };
            PluginOverall.SearchWindowInputDataIdentifies.Clear();
            PluginOverall.SearchWindowInputDataAnalyzers.Clear();
            PluginOverall.SearchWindowInputDataIdentifies["Kitopia"] = [];
            PluginOverall.SearchWindowInputDataAnalyzers["Kitopia"] = [];
            var index = DispatchProxy.Create<IIndexService, SearchServiceProxy>();
            var proxy = (SearchServiceProxy)index;
            using var services = new ServiceCollection().AddSingleton(index)
                .AddSingleton(DispatchProxy.Create<IAppToolService, SearchServiceProxy>()).BuildServiceProvider();
            ServiceManager.Services = services;
            var model = new SearchWindowViewModel(index, DispatchProxy.Create<IIndexMaintenanceService, SearchServiceProxy>(),
                DispatchProxy.Create<ISearchItemTool, SearchServiceProxy>());
            var view = new SearchWindow { DataContext = model };
            var content = view.Content;
            view.Content = null;
            var window = new Window { Content = content, DataContext = model, Width = 800, Height = 300 };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                await test(model, proxy, view);
            }
            finally
            {
                model.Search = string.Empty;
                Dispatcher.UIThread.RunJobs();
                model.FilePreview.Dispose();
                window.Close();
                ServiceManager.Services = originalServices;
                ConfigManger.Configs = originalConfigs;
                Lang.Current.UseLanguage(originalLanguage);
                PluginOverall.SearchWindowInputDataIdentifies.Clear();
                PluginOverall.SearchWindowInputDataAnalyzers.Clear();
                foreach (var pair in identifiers) PluginOverall.SearchWindowInputDataIdentifies[pair.Key] = pair.Value;
                foreach (var pair in analyzers) PluginOverall.SearchWindowInputDataAnalyzers[pair.Key] = pair.Value;
            }
            return true;
        });
    }

    [TestMethod]
    public async Task IndexStatus_RebuildCommand_UsesStagedRebuildWithoutReset()
    {
        var index = DispatchProxy.Create<IIndexService, SearchServiceProxy>();
        using var page = new IndexStatusPageViewModel(index,
            DispatchProxy.Create<IIndexMaintenanceService, SearchServiceProxy>(),
            DispatchProxy.Create<INavigationService, SearchServiceProxy>(),
            DispatchProxy.Create<PluginCore.Notifications.INotificationService, SearchServiceProxy>());
        await page.RebuildCommand.ExecuteAsync(null);
        CollectionAssert.AreEqual(new[] { nameof(IIndexService.RebuildAsync) }, ((SearchServiceProxy)index).IndexWrites);
        Assert.IsFalse(page.IsIndexingActive);
    }

    [TestMethod]
    public async Task IndexStatus_RefreshApplicationsUnsupported_DisablesCommandAndSkipsMaintenance()
    {
        var maintenance = DispatchProxy.Create<IIndexMaintenanceService, SearchServiceProxy>();
        var notifications = DispatchProxy.Create<INotificationService, SearchServiceProxy>();
        using var page = new IndexStatusPageViewModel(DispatchProxy.Create<IIndexService, SearchServiceProxy>(),
            maintenance, DispatchProxy.Create<INavigationService, SearchServiceProxy>(), notifications);

        Assert.IsFalse(page.CanRefreshApplications);
        Assert.IsFalse(page.RefreshApplicationsCommand.CanExecute(null));
        await page.RefreshApplicationsCommand.ExecuteAsync(null);
        Assert.IsEmpty(((SearchServiceProxy)maintenance).IndexWrites);
        Assert.IsEmpty(((SearchServiceProxy)notifications).Notifications);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task IndexStatus_RefreshApplications_DeduplicatesWithoutInterruptingFileIndexing(bool fail)
    {
        var index = DispatchProxy.Create<IIndexService, SearchServiceProxy>();
        var maintenance = DispatchProxy.Create<IIndexMaintenanceService, SearchServiceProxy>();
        var proxy = (SearchServiceProxy)maintenance;
        var refresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        proxy.ApplicationRefresh = refresh.Task;
        var notifications = DispatchProxy.Create<INotificationService, SearchServiceProxy>();
        using var page = new IndexStatusPageViewModel(index, maintenance,
            DispatchProxy.Create<INavigationService, SearchServiceProxy>(), notifications)
        {
            Status = IndexStatusSnapshot.Empty with { IsRebuilding = true, LastError = "file error" }
        };
        var command = page.RefreshApplicationsCommand;
        Assert.IsTrue(page.CanRefreshApplications);
        Assert.IsTrue(command.CanExecute(null));
        var first = command.ExecuteAsync(null);
        try
        {
            Assert.IsFalse(command.CanExecute(null));
            var duplicate = command.ExecuteAsync(null);
            Assert.IsFalse(command.CanExecute(null));
            Assert.IsTrue(page.CancelIndexingCommand.CanExecute(null));
            if (fail) refresh.SetException(new InvalidOperationException("app error"));
            else refresh.SetResult();
            await Task.WhenAll(first, duplicate).WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            refresh.TrySetCanceled();
        }

        Assert.IsTrue(command.CanExecute(null));
        CollectionAssert.AreEqual(new[] { nameof(IIndexMaintenanceService.RefreshApplicationsAsync) }, proxy.IndexWrites);
        Assert.IsFalse(((SearchServiceProxy)index).IndexCancelled);
        Assert.IsEmpty(((SearchServiceProxy)index).IndexWrites);
        Assert.AreEqual("file error", page.LatestErrorText);
        var messages = ((SearchServiceProxy)notifications).Notifications;
        if (fail)
        {
            Assert.AreEqual((Lang.Get("lang.kitopia.refresh_application_index_failed"), "app error", NotificationSeverity.Error),
                messages.Single());
        }
        else Assert.IsEmpty(messages);
    }

    private class SearchServiceProxy : DispatchProxy
    {
        public Task? ApplicationRefresh { get; set; }
        public bool IndexCancelled { get; private set; }
        public List<(string Title, string Body, NotificationSeverity Severity)> Notifications { get; } = [];
        public List<string> IndexWrites { get; } = [];
        public IReadOnlyList<SearchIndexResult> PinyinResults { get; set; } =
        [new(new SearchEntry { OnlyKey = "https://example.com", DisplayName = "Lexical result", FileType = FileType.URL }, 1, null)];

        public Action? BeforePinyinReturn { get; set; }
        public IReadOnlyList<SearchIndexResult>? PreparedPinyinResults { get; private set; }

        public Channel<(string Query, CancellationToken Token)> Started { get; } = Channel.CreateUnbounded<(string, CancellationToken)>();
        public Func<string, CancellationToken, Task<IReadOnlyList<SearchIndexResult>>> Search { get; set; } = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod!.Name)
            {
                case nameof(IIndexService.GetStatus): return IndexStatusSnapshot.Empty;
                case "add_StatusChanged" or "remove_StatusChanged":
                case nameof(IAppToolService.LoadIcon): return null;
                case nameof(IIndexService.CancelIndexing):
                    IndexCancelled = true;
                    return null;
                case "get_" + nameof(IIndexMaintenanceService.CanRefreshApplications): return ApplicationRefresh is not null;
                case nameof(IIndexMaintenanceService.RefreshApplicationsAsync):
                    IndexWrites.Add(targetMethod.Name);
                    return ApplicationRefresh ?? throw new NotSupportedException();
                case nameof(INotificationService.NotifyAsync):
                    Notifications.Add(((string)args![0]!, (string)args[1]!, (NotificationSeverity)args[2]!));
                    return Task.CompletedTask;
                case nameof(IIndexMaintenanceService.StopBackgroundIndexingAsync):
                case nameof(IIndexMaintenanceService.RefreshManagedFilesAsync):
                case nameof(IIndexMaintenanceService.RefreshEverythingFilesAsync):
                case nameof(IIndexService.ResetAsync) or nameof(IIndexService.RebuildAsync) or nameof(IIndexService.IndexIncrementalAsync):
                    IndexWrites.Add(targetMethod.Name);
                    return Task.CompletedTask;
            }
            if (targetMethod.Name == nameof(ISearchItemTool.IgnoreItem))
            {
                ConfigManger.Config.ignoreItems.Add(((SearchViewItem)args![0]!).OnlyKey);
                return null;
            }
            if (targetMethod.Name == nameof(IIndexService.SearchPinyin))
            {
                BeforePinyinReturn?.Invoke();
                return PinyinResults;
            }
            if (targetMethod.Name != nameof(IIndexService.SearchAsync)) throw new NotSupportedException(targetMethod.Name);
            var query = (string)args![0]!;
            var token = (CancellationToken)args[2]!;
            PreparedPinyinResults = (IReadOnlyList<SearchIndexResult>?)args[3];
            Started.Writer.TryWrite((query, token));
            return Search(query, token);
        }
    }
}
