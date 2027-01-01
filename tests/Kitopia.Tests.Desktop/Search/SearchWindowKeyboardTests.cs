using System.Reflection;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Input.Raw;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Messaging;
using Kitopia.Desktop.Abstractions.Shell;
using Kitopia.Desktop.Features.Indexing;
using Kitopia.Desktop.Features.PluginHost;
using Kitopia.Desktop.Features.Search;
using Kitopia.Desktop.Features.Search.ProcessUsage;
using Kitopia.Desktop.Features.Search.Services;
using Kitopia.Desktop.Features.Search.ViewModels;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Services.Plugin;
using Kitopia.Desktop.Services;
using Kitopia.Desktop.Controls;
using Kitopia.Desktop.Windows;
using KitopiaEx.Actions;
using KitopiaEx.ScreenCaptureExs;
using Kitopia.Feature.Localization;
using Microsoft.Extensions.DependencyInjection;
using ObservableCollections;
using PluginCore;
using PluginCore.Config;
using PluginCore.SearchWindow.InputData;
using PluginCore.SearchWindow.InputDataAnalyzer;
using Mat = OpenCvSharp.Mat;
using MatType = OpenCvSharp.MatType;

namespace KitopiaTest.Search;

[TestClass]
[DoNotParallelize]
public sealed class SearchWindowKeyboardTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SearchWindow_BorderSetting_AppliesAtCreationAndDuringUseWithoutChangingInternalBorders(bool initiallyHidden)
    {
        await RunAsync((window, _, _) =>
        {
            var config = ConfigManger.Config;
            Assert.AreEqual(initiallyHidden ? WindowDecorations.None : WindowDecorations.BorderOnly, window.WindowDecorations);
            var header = window.FindControl<Border>("SearchHeader")!;
            var input = window.FindControl<TextBox>("tx")!;
            var headerThickness = header.BorderThickness;
            var inputThickness = input.BorderThickness;
            foreach (var hidden in new[] { !initiallyHidden, initiallyHidden })
            {
                config.hideSearchWindowBorder = hidden;
                config.OnConfigChanged(this, nameof(KitopiaConfig.hideSearchWindowBorder), hidden);
                Assert.AreEqual(hidden ? WindowDecorations.None : WindowDecorations.BorderOnly, window.WindowDecorations);
                Assert.AreEqual(headerThickness, header.BorderThickness);
                Assert.AreEqual(inputThickness, input.BorderThickness);
            }
            return Task.CompletedTask;
        }, initiallyHidden);
    }

    [TestMethod]
    [DataRow("Light")]
    [DataRow("Dark")]
    public async Task SearchHeader_LanguageChanges_PreservesFilters(string themeName)
    {
        await RunAsync(async (window, model, _) =>
        {
            var originalLanguage = Lang.Current.Language;
            try
            {
                var theme = themeName == "Light" ? ThemeVariant.Light : ThemeVariant.Dark;
                Application.Current!.RequestedThemeVariant = theme;
                window.RequestedThemeVariant = theme;
                var types = new[] { FileType.应用程序, FileType.PDF文档, FileType.Word文档, FileType.PPT文档,
                    FileType.文件, FileType.图像, FileType.窗口, FileType.Excel文档 };
                foreach (var type in types)
                {
                    model.FileTypes.Add(new FileTypeFilter { FileType = type });
                    model.Items.Add(new SearchViewItem { ItemDisplayName = type.ToString(), FileType = type, IconSymbol = 0xF6EC });
                }
                model.ShowFileTypeFilter = true;
                Dispatcher.UIThread.RunJobs();
                var filters = window.FindControl<ItemsControl>("FileTypeFilters")!;
                var buttons = filters.GetVisualDescendants().OfType<ToggleButton>().ToArray();
                Assert.HasCount(types.Length, buttons);
                Assert.IsTrue(buttons.All(button => button.FontWeight == FontWeight.Normal && button.Height == 28));
                Assert.IsTrue(buttons.All(button => ((ISolidColorBrush)button.Background!).Color == Colors.Transparent));

                var point = buttons[0].TranslatePoint(new Point(12, 12), window)!.Value;
                window.MouseMove(point);
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
                var deadline = DateTime.UtcNow.AddSeconds(5);
                while (model.ItemsView.Count != 1 && DateTime.UtcNow < deadline)
                {
                    await Task.Delay(10);
                    Dispatcher.UIThread.RunJobs();
                }
                Assert.AreEqual(true, buttons[0].IsChecked);
                Assert.IsTrue(model.FileTypes[0].IsChecked);
                Assert.HasCount(1, model.ItemsView);
                window.MouseMove(default);

                foreach (var language in new[] { "zh-CN", "en-US", "zh-CN" })
                {
                    Lang.Current.UseLanguage(language);
                    Dispatcher.UIThread.RunJobs();
                    Assert.AreEqual(language == "en-US" ? "Applications" : "应用程序", buttons[0].Content);
                    Assert.AreEqual(true, buttons[0].IsChecked);
                    for (var i = 0; i < types.Length; i++)
                        Assert.AreEqual(Lang.Get(types[i]), buttons[i].Content);
                    var surface = buttons[0].GetVisualDescendants().OfType<ContentPresenter>().First();
                    var selected = (ISolidColorBrush)window.FindResource(theme, "KitopiaBadgeCurrentForeground")!;
                    Assert.AreEqual(selected.Color, ((ISolidColorBrush)surface.Foreground!).Color);

                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                }

                foreach (var type in Enum.GetValues<FileType>().Except(types))
                    model.FileTypes.Add(new FileTypeFilter { FileType = type });
                Lang.Current.UseLanguage("en-US");
                Dispatcher.UIThread.RunJobs();
                CollectionAssert.AreEquivalent(Enum.GetValues<FileType>().Select(type => Lang.Get(type)).ToArray(),
                    filters.GetVisualDescendants().OfType<ToggleButton>().Select(button => (string)button.Content!).ToArray());
                var scroll = filters.GetVisualAncestors().OfType<ScrollViewer>().First();
                Assert.IsGreaterThan(scroll.Viewport.Width, scroll.Extent.Width);
                Assert.AreEqual(28, filters.Bounds.Height);
                scroll.Offset = new Vector(scroll.Extent.Width, 0);
                Dispatcher.UIThread.RunJobs();
                Assert.IsGreaterThan(0, scroll.Offset.X);
                model.DirectorySearchPath = "C:\\Documents";
                Dispatcher.UIThread.RunJobs();
                Assert.IsFalse(window.FindControl<ItemsControl>("InputContentChips")!.IsEffectivelyVisible);
            }
            finally
            {
                Lang.Current.UseLanguage(originalLanguage);
            }
        });
    }

    [TestMethod]
    [DataRow("Light")]
    [DataRow("Dark")]
    public async Task Selection_ResultAndShortcut_AlwaysMatchesVisibleHighlight(string themeName)
    {
        await RunAsync((window, model, _) =>
        {
            var theme = themeName == "Light" ? ThemeVariant.Light : ThemeVariant.Dark;
            Application.Current!.RequestedThemeVariant = theme;
            window.RequestedThemeVariant = theme;
            using var themeService = new ThemeChange();
            themeService.SetAccentColor(false, "#009688");
            var input = window.FindControl<TextBox>("tx")!;
            var results = window.FindControl<ListBox>("dataGrid")!;
            var shortcuts = window.FindControl<ListBox>("PinnedList")!;
            model.PinnedItems.Add(new SearchViewItem { ItemDisplayName = "Extract text", IconSymbol = 0xF6EC });
            model.ShowPinnedItems = true;
            model.Items.Add(new SearchViewItem { ItemDisplayName = "First result", IconSymbol = 0xF6EC });
            model.Items.Add(new SearchViewItem { ItemDisplayName = "Second result", IconSymbol = 0xF6EC });
            Dispatcher.UIThread.RunJobs();
            input.Focus();

            var first = (ListBoxItem)results.ContainerFromIndex(0)!;
            var second = (ListBoxItem)results.ContainerFromIndex(1)!;
            var shortcut = (ListBoxItem)shortcuts.ContainerFromIndex(0)!;
            var firstSurface = first.GetVisualChildren().OfType<ContentPresenter>().Single();
            var secondSurface = second.GetVisualChildren().OfType<ContentPresenter>().Single();
            var shortcutSurface = shortcut.GetVisualChildren().OfType<ContentPresenter>().Single();
            var primary = ((ISolidColorBrush)window.FindResource(theme, "SemiColorPrimary")!).Color;
            var fill = ((ISolidColorBrush)window.FindResource(theme, "SemiColorFill1")!).Color;

            Assert.IsTrue(input.IsFocused);
            Assert.AreEqual(-1, results.SelectedIndex);
            Assert.IsNull(model.SelectedItem);
            Assert.IsFalse(first.IsSelected);
            Assert.AreEqual(Colors.Transparent, ((ISolidColorBrush)firstSurface.BorderBrush!).Color);

            window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            Assert.IsTrue(first.IsSelected);
            Assert.AreEqual(primary, ((ISolidColorBrush)firstSurface.BorderBrush!).Color);
            Assert.AreEqual(fill, ((ISolidColorBrush)firstSurface.Background!).Color);
            Assert.AreEqual(Colors.Transparent, ((ISolidColorBrush)secondSurface.BorderBrush!).Color);
            Assert.AreEqual(Colors.Transparent, ((ISolidColorBrush)shortcutSurface.BorderBrush!).Color);
            Assert.AreEqual(new Thickness(1), firstSurface.BorderThickness);
            Assert.AreEqual(new CornerRadius(6), firstSurface.CornerRadius);

            var hoverPoint = second.TranslatePoint(new Point(100, second.Bounds.Height / 2), window)!.Value;
            window.MouseMove(hoverPoint);
            Dispatcher.UIThread.RunJobs();
            Assert.IsFalse(second.IsSelected);
            Assert.AreEqual(Colors.Transparent, ((ISolidColorBrush)secondSurface.BorderBrush!).Color);
            Assert.AreEqual(primary, ((ISolidColorBrush)firstSurface.BorderBrush!).Color);
            window.MouseMove(default);

            AvaloniaHeadlessPlatform.ForceRenderTimerTick();

            window.KeyPress(Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp, null);
            Assert.IsFalse(first.IsSelected);
            Assert.IsTrue(shortcut.IsSelected);
            Assert.AreEqual(Colors.Transparent, ((ISolidColorBrush)firstSurface.BorderBrush!).Color);
            Assert.AreEqual(Colors.Transparent, ((ISolidColorBrush)firstSurface.Background!).Color);
            Assert.AreEqual(primary, ((ISolidColorBrush)shortcutSurface.BorderBrush!).Color);

            window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            Assert.IsTrue(first.IsSelected);
            Assert.IsFalse(shortcut.IsSelected);
            Assert.AreEqual(primary, ((ISolidColorBrush)firstSurface.BorderBrush!).Color);
            Assert.AreEqual(Colors.Transparent, ((ISolidColorBrush)shortcutSurface.BorderBrush!).Color);
            window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            Assert.AreSame(model.Items[1], model.SelectedItem);
            Assert.IsTrue(second.IsSelected);
            Assert.AreEqual(Colors.Transparent, ((ISolidColorBrush)firstSurface.BorderBrush!).Color);
            Assert.AreEqual(primary, ((ISolidColorBrush)secondSurface.BorderBrush!).Color);
            results.SelectedIndex = -1;
            Assert.IsFalse(second.IsSelected);
            Assert.AreEqual(Colors.Transparent, ((ISolidColorBrush)secondSurface.BorderBrush!).Color);
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public Task Search_HidingEndsPreviewAndSelectionWithoutDiscardingResults() =>
        RunAsync(async (window, model, _) =>
        {
            var index = (SearchServicesProxy)ServiceManager.RequiredServices.GetRequiredService<IIndexService>();
            index.Results = [new SearchIndexResult(new SearchEntry
            {
                OnlyKey = "preview.docx", DisplayName = "preview", FileType = FileType.Word文档
            }, 1, null)];
            model.Search = "preview";
            await model.ActiveSearchTask.WaitAsync(TimeSpan.FromSeconds(5));
            // A single non-semantic hit requires an explicit switch to preview mode.
            model.TogglePreviewModeCommand.Execute(null);
            Assert.AreEqual("preview.docx", model.FilePreview.SelectedPath);
            window.Hide();
            Assert.AreEqual("", model.FilePreview.SelectedPath);
            Assert.HasCount(1, model.Items);
            model.SelectedItem = null;
            model.SelectedItem = model.Items[0];
            Assert.AreEqual("", model.FilePreview.SelectedPath);
            window.Show();
            Assert.AreEqual("preview.docx", model.FilePreview.SelectedPath);
            model.SetSelectMode(true, _ => Assert.Fail("Cancelled selection was invoked."));
            window.Hide();
            Assert.IsFalse(model.NowInSelectMode);
        });

    [TestMethod]
    [DataRow(FileType.URL, false)]
    [DataRow(FileType.Word文档, true)]
    public async Task Search_ResultsArrive_SelectsFirstResultAndEnterOpensIt(FileType fileType, bool preview)
    {
        await RunAsync(async (window, model, services) =>
        {
            var input = window.FindControl<TextBox>("tx")!;
            var results = window.FindControl<ListBox>("dataGrid")!;
            var shortcuts = window.FindControl<ListBox>("PinnedList")!;
            var index = (SearchServicesProxy)ServiceManager.RequiredServices.GetRequiredService<IIndexService>();
            index.Results = Enumerable.Range(0, 3).Select(i => new SearchIndexResult(new SearchEntry
            {
                OnlyKey = $"https://example.com/document-{i}", DisplayName = $"Document {i}", FileType = fileType
            }, 1, null)).ToArray();
            model.Search = "query";
            await model.ActiveSearchTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(0, index.SemanticSearchCount);
            Dispatcher.UIThread.RunJobs();
            Assert.HasCount(3, results.Items);
            Assert.AreEqual(preview, model.IsPreviewMode);
            Assert.IsTrue(input.IsFocused);
            if (preview)
            {
                Assert.AreEqual(0, results.SelectedIndex);
                Assert.AreEqual(-1, shortcuts.SelectedIndex);
                Assert.AreSame(model.Items[0], model.SelectedItem);
                Assert.AreEqual(model.Items[0].OnlyKey, model.FilePreview.SelectedPath);

                foreach (var showDocument in new[] { true, false })
                {
                    model.ItemsView.AttachFilter(item => showDocument && ReferenceEquals(item, model.Items[2]));
                    Dispatcher.UIThread.RunJobs();
                    model.TogglePreviewModeCommand.Execute(null);
                    model.TogglePreviewModeCommand.Execute(null);
                    Dispatcher.UIThread.RunJobs();
                    var visible = showDocument ? model.Items[2] : null;
                    Assert.AreSame(visible, model.SelectedItem);
                    Assert.AreSame(visible, results.SelectedItem);
                    Assert.AreEqual(visible?.OnlyKey ?? "", model.FilePreview.SelectedPath);
                }
                model.ItemsView.ResetFilter();
                Dispatcher.UIThread.RunJobs();
                model.TogglePreviewModeCommand.Execute(null);
                model.TogglePreviewModeCommand.Execute(null);
                Assert.AreSame(model.Items[0], model.SelectedItem);

                var expected = model.Items[1];
                results.SelectedItem = expected;
                model.TogglePreviewModeCommand.Execute(null);
                Assert.IsFalse(model.IsPreviewMode);
                model.TogglePreviewModeCommand.Execute(null);
                Assert.IsTrue(model.IsPreviewMode);
                Assert.AreSame(expected, model.SelectedItem);

                window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
                Assert.AreSame(model.Items[2], model.SelectedItem);
                Assert.IsTrue(results.IsKeyboardFocusWithin);
                window.KeyPress(Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp, null);
                Assert.AreSame(expected, model.SelectedItem);

                window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
                Assert.AreSame(expected, await services.Opened.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            }
            else
            {
                Assert.AreEqual(0, results.SelectedIndex);
                Assert.AreEqual(-1, shortcuts.SelectedIndex);
                Assert.AreSame(model.Items[0], model.SelectedItem);
                Assert.AreEqual("", model.FilePreview.SelectedPath);

                window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
                Assert.AreEqual(1, results.SelectedIndex);
                Assert.IsTrue(results.IsKeyboardFocusWithin);
                window.KeyPress(Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp, null);
                Assert.AreEqual(0, results.SelectedIndex);
                window.KeyPress(Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp, null);
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(input.IsFocused);
                Assert.AreEqual(0, results.SelectedIndex);
                Assert.AreSame(model.Items[0], model.SelectedItem);
                Assert.AreEqual("", model.FilePreview.SelectedPath);

                model.Items.Add(new SearchViewItem { ItemDisplayName = "Later result", IconSymbol = 0xF6EC });
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(0, results.SelectedIndex);
                var expected = model.Items[0];
                window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
                Assert.AreSame(expected, await services.Opened.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            }
        });
    }

    [TestMethod]
    public async Task Search_FilterChanges_SelectsFirstVisibleAndEmptyResultsDoNotOpen()
    {
        await RunAsync(async (window, model, services) =>
        {
            var index = (SearchServicesProxy)ServiceManager.RequiredServices.GetRequiredService<IIndexService>();
            index.Results = new[] { FileType.URL, FileType.数学运算 }.Select((type, i) =>
                new SearchIndexResult(new SearchEntry
                {
                    OnlyKey = $"result-{i}", DisplayName = $"Result {i}", FileType = type
                }, 1, null)).ToArray();
            model.Search = "q";
            for (var i = 0; i < 100 && model.Items.Count != 2; i++)
            {
                await Task.Delay(20);
                Dispatcher.UIThread.RunJobs();
            }
            Assert.HasCount(2, model.Items);
            var expected = model.Items[1];
            model.FileTypes.Add(new FileTypeFilter { FileType = FileType.图像, IsChecked = true });
            model.UpdateFilter();
            Dispatcher.UIThread.RunJobs();
            Assert.IsNull(model.SelectedItem);
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            Assert.IsFalse(services.Opened.Task.IsCompleted);

            foreach (var filter in model.FileTypes) filter.IsChecked = filter.FileType == expected.FileType;
            model.UpdateFilter();
            Dispatcher.UIThread.RunJobs();
            Assert.AreSame(expected, model.SelectedItem);
            Assert.AreSame(expected, window.FindControl<ListBox>("dataGrid")!.SelectedItem);
            Assert.IsTrue(window.FindControl<TextBox>("tx")!.IsFocused);
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            Assert.AreSame(expected, await services.Opened.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        });
    }

    [TestMethod]
    [DataRow("empty", false)]
    [DataRow("empty", true)]
    [DataRow("ordinary", false)]
    [DataRow("ordinary", true)]
    [DataRow("preview", false)]
    [DataRow("preview", true)]
    public async Task InputRegainsFocus_AllListModes_UseSameDefaultAndAdvanceOnDown(string mode, bool hasPinnedItems)
    {
        await RunAsync(async (window, model, services) =>
        {
            var pinned1 = new SearchViewItem { ItemDisplayName = mode == "empty" ? "Pinned 1" : "query Pinned 1", IconSymbol = 0xF6EC, ShowAsMiniApp = true };
            var pinned2 = new SearchViewItem { ItemDisplayName = mode == "empty" ? "Pinned 2" : "query Pinned 2", IconSymbol = 0xF6EC, ShowAsMiniApp = true };
            var first = new SearchViewItem { ItemDisplayName = "First", IconSymbol = 0xF6EC };
            var second = new SearchViewItem { ItemDisplayName = "Second", IconSymbol = 0xF6EC };
            PluginOverall.SearchWindowInputDataAnalyzers["Kitopia"] =
            [
                (() => InputDataAnalyzeTimeFlags.InputEmpty | InputDataAnalyzeTimeFlags.InputChanged,
                    _ => mode == "empty"
                        ? (hasPinnedItems ? [pinned2, pinned1, second, first] : [second, first])
                        : (hasPinnedItems ? [pinned2, pinned1] : []))
            ];
            if (mode == "empty")
                model.LoadLast();
            else
            {
                var index = (SearchServicesProxy)ServiceManager.RequiredServices.GetRequiredService<IIndexService>();
                index.Results = Enumerable.Range(0, 2).Select(i => new SearchIndexResult(new SearchEntry
                {
                    OnlyKey = $"result-{i}", DisplayName = $"Result {i}",
                    FileType = mode == "preview" ? FileType.Word文档 : FileType.URL
                }, 1, null)).ToArray();
                model.Search = "query";
                for (var i = 0; i < 100 && model.Items.Count != (hasPinnedItems ? 4 : 2); i++)
                {
                    await Task.Delay(20);
                    Dispatcher.UIThread.RunJobs();
                }
                if (mode == "preview") model.TogglePreviewModeCommand.Execute(null);
            }
            Dispatcher.UIThread.RunJobs();
            var hasQuickAccess = mode == "empty" && hasPinnedItems;
            Assert.HasCount(hasQuickAccess ? 2 : (hasPinnedItems ? 4 : 2), model.ItemsViewList);
            Assert.AreEqual(mode == "preview", model.IsPreviewMode);
            var input = window.FindControl<TextBox>("tx")!;
            var results = window.FindControl<ListBox>("dataGrid")!;
            var shortcuts = window.FindControl<ListBox>("PinnedList")!;
            var defaultItem = hasQuickAccess ? pinned1 : model.ItemsViewList[0];
            Assert.IsTrue(input.IsFocused);
            Assert.AreSame(defaultItem, model.SelectedPinnedItem ?? model.SelectedItem);

            // Returning by either input focus or Up uses the same default in every mode.
            results.SelectedIndex = 1;
            results.ContainerFromIndex(1)!.Focus();
            input.Focus();
            Assert.IsTrue(input.IsFocused);
            Assert.AreSame(defaultItem, model.SelectedPinnedItem ?? model.SelectedItem);
            Assert.AreEqual(hasQuickAccess ? -1 : 0, results.SelectedIndex);
            Assert.AreEqual(hasQuickAccess ? 0 : -1, shortcuts.SelectedIndex);

            window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            Assert.AreSame(hasQuickAccess ? pinned2 : model.ItemsViewList[1], model.SelectedPinnedItem ?? model.SelectedItem);
            Assert.IsTrue((hasQuickAccess ? shortcuts : results).IsKeyboardFocusWithin);
            window.KeyPress(Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp, null);
            window.KeyPress(Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp, null);
            Assert.IsTrue(input.IsFocused);
            Assert.AreSame(defaultItem, model.SelectedPinnedItem ?? model.SelectedItem);

            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            Assert.AreSame(defaultItem, await services.Opened.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        });
    }

    [TestMethod]
    public async Task Selection_ViewAndFilterChanges_PreserveValidItemAndUseSameDefaultWhenInvalid()
    {
        await RunAsync(async (window, model, _) =>
        {
            var index = (SearchServicesProxy)ServiceManager.RequiredServices.GetRequiredService<IIndexService>();
            index.Results = new[] { FileType.URL, FileType.Word文档, FileType.Word文档 }.Select((type, i) =>
                new SearchIndexResult(new SearchEntry { OnlyKey = $"result-{i}", DisplayName = $"Result {i}", FileType = type }, 1, null)).ToArray();
            model.Search = "query";
            for (var i = 0; i < 100 && model.Items.Count != 3; i++)
            {
                await Task.Delay(20);
                Dispatcher.UIThread.RunJobs();
            }
            Assert.HasCount(3, model.ItemsViewList);
            var first = model.ItemsViewList[0];
            var selected = model.ItemsViewList[2];
            model.TogglePreviewModeCommand.Execute(null);
            Assert.IsTrue(model.IsPreviewMode);
            Assert.AreSame(first, model.SelectedItem);
            model.SelectedItem = selected;
            model.TogglePreviewModeCommand.Execute(null);
            model.TogglePreviewModeCommand.Execute(null);
            Assert.AreSame(selected, model.SelectedItem);

            var input = window.FindControl<TextBox>("tx")!;
            var results = window.FindControl<ListBox>("dataGrid")!;
            results.ContainerFromIndex(2)!.Focus();
            input.Focus();
            Assert.AreSame(first, model.SelectedItem);
            Assert.AreEqual("", model.FilePreview.SelectedPath);

            model.SelectedItem = selected;
            foreach (var filter in model.FileTypes) filter.IsChecked = filter.FileType == FileType.Word文档;
            model.UpdateFilter();
            Assert.AreSame(selected, model.SelectedItem);
            model.UpdateSelection(resetToDefault: true);
            Assert.AreSame(model.ItemsViewList[0], model.SelectedItem);
            Assert.AreNotSame(first, model.SelectedItem);

            var pinned1 = new SearchViewItem { ItemDisplayName = "Pinned 1", IconSymbol = 0xF6EC };
            var pinned2 = new SearchViewItem { ItemDisplayName = "Pinned 2", IconSymbol = 0xF6EC };
            model.PinnedItems.Add(pinned1);
            model.PinnedItems.Add(pinned2);
            model.ShowPinnedItems = true;
            model.UpdateSelection(resetToDefault: true);
            Assert.AreSame(pinned1, model.SelectedPinnedItem);
            model.SelectedPinnedItem = pinned2;
            model.UpdateFilter();
            Assert.AreSame(pinned2, model.SelectedPinnedItem);
            model.PinnedItems.Remove(pinned2);
            model.UpdateSelection();
            Assert.AreSame(pinned1, model.SelectedPinnedItem);
            model.ShowPinnedItems = false;
            model.UpdateSelection();
            Assert.IsNull(model.SelectedPinnedItem);
            Assert.AreSame(model.ItemsViewList[0], model.SelectedItem);

            model.ItemsView.AttachFilter(_ => false);
            model.UpdateSelection(resetToDefault: true);
            Assert.IsNull(model.SelectedItem);
            Assert.IsNull(model.SelectedPinnedItem);
        });
    }

    [TestMethod]
    public async Task ArrowKeys_ShortcutsAndResults_KeepOneSelectionAndRestoreShortcut()
    {
        await RunAsync((window, model, _) =>
        {
            var input = window.FindControl<TextBox>("tx")!;
            var shortcuts = window.FindControl<ListBox>("PinnedList")!;
            var results = window.FindControl<ListBox>("dataGrid")!;
            model.PinnedItems.Add(new SearchViewItem { ItemDisplayName = "Extract text", IconSymbol = 0xF6EC });
            model.PinnedItems.Add(new SearchViewItem { ItemDisplayName = "Compress image", IconSymbol = 0xF6EC });
            model.ShowPinnedItems = true;
            model.Items.Add(new SearchViewItem { ItemDisplayName = "Result", IconSymbol = 0xF6EC });
            Dispatcher.UIThread.RunJobs();
            input.Focus();

            window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            Assert.AreEqual(0, shortcuts.SelectedIndex);
            Assert.IsTrue(shortcuts.IsKeyboardFocusWithin);
            Assert.AreEqual(-1, results.SelectedIndex);

            window.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, null);
            Assert.AreEqual(1, shortcuts.SelectedIndex);
            window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            Assert.AreEqual(0, results.SelectedIndex);
            Assert.IsTrue(results.IsKeyboardFocusWithin);
            Assert.AreEqual(-1, shortcuts.SelectedIndex);

            window.KeyPress(Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp, null);
            Assert.AreEqual(1, shortcuts.SelectedIndex);
            Assert.IsTrue(shortcuts.IsKeyboardFocusWithin);
            Assert.AreEqual(-1, results.SelectedIndex);
            window.KeyPress(Key.Left, RawInputModifiers.None, PhysicalKey.ArrowLeft, null);
            Assert.AreEqual(0, shortcuts.SelectedIndex);
            window.KeyPress(Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp, null);
            Assert.IsTrue(input.IsFocused);
            Assert.AreEqual(0, shortcuts.SelectedIndex);
            Assert.AreEqual(-1, results.SelectedIndex);
            Assert.IsNull(model.SelectedItem);
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public async Task ArrowKeys_PinnedHistoryItems_AllowNavigationWithUpDownAndLeftRight()
    {
        await RunAsync((window, model, _) =>
        {
            var input = window.FindControl<TextBox>("tx")!;
            var shortcuts = window.FindControl<ListBox>("PinnedList")!;
            var results = window.FindControl<ListBox>("dataGrid")!;
            model.PinnedItems.Add(new SearchViewItem { ItemDisplayName = "History 1", IconSymbol = 0xF6EC });
            model.PinnedItems.Add(new SearchViewItem { ItemDisplayName = "History 2", IconSymbol = 0xF6EC });
            model.PinnedItems.Add(new SearchViewItem { ItemDisplayName = "History 3", IconSymbol = 0xF6EC });
            model.ShowPinnedItems = true;
            Dispatcher.UIThread.RunJobs();
            input.Focus();

            // Down from input enters PinnedList at index 0
            window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            Assert.AreEqual(0, shortcuts.SelectedIndex);
            Assert.IsTrue(shortcuts.IsKeyboardFocusWithin);

            // Down navigates forward through history items
            window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            Assert.AreEqual(1, shortcuts.SelectedIndex);
            Assert.IsTrue(shortcuts.IsKeyboardFocusWithin);

            window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            Assert.AreEqual(2, shortcuts.SelectedIndex);
            Assert.IsTrue(shortcuts.IsKeyboardFocusWithin);

            // At the last history item with no results below, Down loops back to the first history item
            window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            Assert.AreEqual(0, shortcuts.SelectedIndex);
            Assert.IsTrue(shortcuts.IsKeyboardFocusWithin);

            // Up from index 0 returns focus to input
            window.KeyPress(Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp, null);
            Assert.IsTrue(input.IsFocused);
            Assert.AreEqual(0, shortcuts.SelectedIndex);

            // Left and Right keys still switch items
            window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            Assert.AreEqual(1, shortcuts.SelectedIndex);

            window.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, null);
            Assert.AreEqual(2, shortcuts.SelectedIndex);

            window.KeyPress(Key.Left, RawInputModifiers.None, PhysicalKey.ArrowLeft, null);
            Assert.AreEqual(1, shortcuts.SelectedIndex);

            window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            Assert.AreEqual(2, shortcuts.SelectedIndex);

            window.KeyPress(Key.Left, RawInputModifiers.None, PhysicalKey.ArrowLeft, null);
            Assert.AreEqual(1, shortcuts.SelectedIndex);

            window.KeyPress(Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp, null);
            Assert.AreEqual(0, shortcuts.SelectedIndex);

            window.KeyPress(Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp, null);
            Assert.IsTrue(input.IsFocused);

            // Test cyclical navigation: input -> history list -> results list -> history list -> results list
            model.Items.Add(new SearchViewItem { ItemDisplayName = "Result 1", IconSymbol = 0xF6EC });
            model.Items.Add(new SearchViewItem { ItemDisplayName = "Result 2", IconSymbol = 0xF6EC });
            Dispatcher.UIThread.RunJobs();

            // 1. From input down to history list
            window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            Assert.AreEqual(1, shortcuts.SelectedIndex);
            window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            Assert.AreEqual(2, shortcuts.SelectedIndex);

            // 2. From last history item down to results list
            window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            Assert.AreEqual(0, results.SelectedIndex);
            Assert.IsTrue(results.IsKeyboardFocusWithin);
            Assert.AreEqual(-1, shortcuts.SelectedIndex);

            window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            Assert.AreEqual(1, results.SelectedIndex);
            Assert.IsTrue(results.IsKeyboardFocusWithin);

            // 3. Cycle: from last result item down loops back to history list
            window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            Assert.AreEqual(0, shortcuts.SelectedIndex);
            Assert.IsTrue(shortcuts.IsKeyboardFocusWithin);
            Assert.AreEqual(-1, results.SelectedIndex);

            // 4. Continue cycle through history and back to results
            window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            Assert.AreEqual(1, shortcuts.SelectedIndex);
            window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            Assert.AreEqual(2, shortcuts.SelectedIndex);
            window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            Assert.AreEqual(0, results.SelectedIndex);
            Assert.IsTrue(results.IsKeyboardFocusWithin);

            // Up from results index 0 moves back to history list last item
            window.KeyPress(Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp, null);
            Assert.AreEqual(2, shortcuts.SelectedIndex);
            Assert.IsTrue(shortcuts.IsKeyboardFocusWithin);
            Assert.AreEqual(-1, results.SelectedIndex);

            window.KeyPress(Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp, null);
            Assert.AreEqual(1, shortcuts.SelectedIndex);
            window.KeyPress(Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp, null);
            Assert.AreEqual(0, shortcuts.SelectedIndex);
            window.KeyPress(Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp, null);
            Assert.IsTrue(input.IsFocused);
            Assert.AreEqual(0, shortcuts.SelectedIndex);
            Assert.AreEqual(-1, results.SelectedIndex);

            return Task.CompletedTask;
        });
    }

    [TestMethod]
    [DataRow(true, true)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(false, false)]
    public async Task DefaultSelection_LoadLast_PrefersPinnedThenResultsAndEnterOpensIt(bool hasPinnedItems, bool navigateBeforeEnter)
    {
        await RunAsync(async (window, model, services) =>
        {
            var input = window.FindControl<TextBox>("tx")!;
            var shortcuts = window.FindControl<ListBox>("PinnedList")!;
            var results = window.FindControl<ListBox>("dataGrid")!;
            var pinned1 = new SearchViewItem { ItemDisplayName = "Pinned 1", OnlyKey = "key1", IconSymbol = 0xF6EC, ShowAsMiniApp = true };
            var pinned2 = new SearchViewItem { ItemDisplayName = "Pinned 2", OnlyKey = "key2", IconSymbol = 0xF6EC, ShowAsMiniApp = true };
            var result = new SearchViewItem { ItemDisplayName = "Result 1", OnlyKey = "result1", IconSymbol = 0xF6EC };
            var secondResult = new SearchViewItem { ItemDisplayName = "Result 2", OnlyKey = "result2", IconSymbol = 0xF6EC };
            PluginOverall.SearchWindowInputDataAnalyzers["Kitopia"] =
            [
                (() => InputDataAnalyzeTimeFlags.InputEmpty, _ => hasPinnedItems ? [pinned2, pinned1, secondResult, result] : [secondResult, result])
            ];
            model.LoadLast();
            Dispatcher.UIThread.RunJobs();

            Assert.IsTrue(input.IsFocused);
            Assert.AreSame(hasPinnedItems ? pinned1 : null, model.SelectedPinnedItem);
            Assert.AreSame(hasPinnedItems ? pinned1 : null, shortcuts.SelectedItem);
            Assert.AreEqual(hasPinnedItems ? 0 : -1, shortcuts.SelectedIndex);
            Assert.AreSame(hasPinnedItems ? null : result, model.SelectedItem);
            Assert.AreEqual(hasPinnedItems ? -1 : 0, results.SelectedIndex);

            if (navigateBeforeEnter)
            {
                window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
                var list = hasPinnedItems ? shortcuts : results;
                Assert.AreEqual(1, list.SelectedIndex);
                Assert.IsTrue(list.IsKeyboardFocusWithin);
                if (hasPinnedItems)
                {
                    Assert.AreSame(pinned2, shortcuts.SelectedItem);
                    window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
                    Assert.AreSame(result, results.SelectedItem);
                    window.KeyPress(Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp, null);
                    Assert.AreSame(pinned2, shortcuts.SelectedItem);
                }
            }
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            Assert.AreSame(hasPinnedItems ? (navigateBeforeEnter ? pinned2 : pinned1) : (navigateBeforeEnter ? secondResult : result),
                await services.Opened.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        });
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task DefaultSelection_SingleItem_DownUsesListBoundary(bool hasPinnedItem)
    {
        await RunAsync((window, model, _) =>
        {
            var pinned = new SearchViewItem { ItemDisplayName = "Pinned", IconSymbol = 0xF6EC, ShowAsMiniApp = true };
            var result = new SearchViewItem { ItemDisplayName = "Result", IconSymbol = 0xF6EC };
            PluginOverall.SearchWindowInputDataAnalyzers["Kitopia"] =
            [
                (() => InputDataAnalyzeTimeFlags.InputEmpty, _ => hasPinnedItem ? [pinned, result] : [result])
            ];
            model.LoadLast();
            Dispatcher.UIThread.RunJobs();
            Assert.IsTrue(window.FindControl<TextBox>("tx")!.IsFocused);

            window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            var results = window.FindControl<ListBox>("dataGrid")!;
            Assert.AreSame(result, results.SelectedItem);
            Assert.IsTrue(results.IsKeyboardFocusWithin);

            window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            if (hasPinnedItem)
            {
                var shortcuts = window.FindControl<ListBox>("PinnedList")!;
                Assert.AreSame(pinned, shortcuts.SelectedItem);
                Assert.IsTrue(shortcuts.IsKeyboardFocusWithin);
                Assert.IsNull(model.SelectedItem);
            }
            else
            {
                Assert.AreSame(result, results.SelectedItem);
                Assert.IsTrue(results.IsKeyboardFocusWithin);
            }
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public async Task ArrowKeys_EmptyAndFilteredResults_UseVisibleItemsWithoutThrowing()
    {
        await RunAsync((window, model, _) =>
        {
            var input = window.FindControl<TextBox>("tx")!;
            var shortcuts = window.FindControl<ListBox>("PinnedList")!;
            var results = window.FindControl<ListBox>("dataGrid")!;
            input.Focus();
            window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            Assert.IsTrue(input.IsFocused);

            model.PinnedItems.Add(new SearchViewItem { ItemDisplayName = "Shortcut", IconSymbol = 0xF6EC });
            model.ShowPinnedItems = true;
            Dispatcher.UIThread.RunJobs();
            window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            Assert.AreEqual(0, shortcuts.SelectedIndex);
            Assert.IsTrue(shortcuts.IsKeyboardFocusWithin);

            model.PinnedItems.Clear();
            model.ShowPinnedItems = false;
            model.Items.Add(new SearchViewItem { ItemDisplayName = "Excluded", FileType = FileType.URL, IconSymbol = 0xF6EC });
            var visible = new SearchViewItem { ItemDisplayName = "Visible", FileType = FileType.数学运算, IconSymbol = 0xF6EC };
            model.Items.Add(visible);
            model.FileTypes.Add(new FileTypeFilter { FileType = visible.FileType, IsChecked = true });
            model.UpdateFilter();
            Dispatcher.UIThread.RunJobs();
            input.Focus();
            window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            Assert.AreSame(visible, results.SelectedItem);
            Assert.IsTrue(results.IsKeyboardFocusWithin);
            window.KeyPress(Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp, null);
            Assert.IsTrue(input.IsFocused);
            Assert.AreEqual(0, results.SelectedIndex);
            Assert.AreSame(visible, model.SelectedItem);
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    [DataRow("shortcut")]
    [DataRow("mouse")]
    public async Task Activate_SelectedShortcut_ExecutesShortcut(string source)
    {
        await RunAsync(async (window, model, services) =>
        {
            var shortcut = new SearchViewItem { ItemDisplayName = "Shortcut", IconSymbol = 0xF6EC };
            model.PinnedItems.Add(shortcut);
            model.ShowPinnedItems = true;
            model.Items.Add(new SearchViewItem { ItemDisplayName = "Result", IconSymbol = 0xF6EC });
            Dispatcher.UIThread.RunJobs();
            window.FindControl<TextBox>("tx")!.Focus();
            window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            if (source == "mouse")
            {
                var button = window.FindControl<ListBox>("PinnedList")!.ContainerFromIndex(0)!
                    .GetVisualDescendants().OfType<Button>().First();
                var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
            }
            else
            {
                window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            }
            Assert.AreSame(shortcut, await services.Opened.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        });
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task EditInput_ListFocused_PreservesFirstCharacterAndSupportsPaste(bool fromShortcuts)
    {
        await RunAsync(async (window, model, _) =>
        {
            var input = window.FindControl<TextBox>("tx")!;
            var list = window.FindControl<ListBox>(fromShortcuts ? "PinnedList" : "dataGrid")!;
            list.ItemsSource = new[] { new SearchViewItem { ItemDisplayName = "Item", IconSymbol = 0xF6EC } };
            model.ShowPinnedItems = fromShortcuts;
            Dispatcher.UIThread.RunJobs();
            list.SelectedIndex = 0;
            list.ContainerFromIndex(0)!.Focus();

            window.KeyPress(Key.A, RawInputModifiers.None, PhysicalKey.A, "a");
            window.KeyTextInput("a");
            Assert.AreEqual("a", input.Text);
            Assert.IsTrue(input.IsFocused);
            input.CaretIndex = 1;
            list.ContainerFromIndex(0)!.Focus();
            window.KeyPress(Key.Back, RawInputModifiers.None, PhysicalKey.Backspace, null);
            Assert.AreEqual("", input.Text);

            list.ContainerFromIndex(0)!.Focus();
            window.KeyTextInput("中文");
            Assert.AreEqual("中文", input.Text);
            Assert.IsTrue(input.IsFocused);

            await window.Clipboard!.SetTextAsync("pasted");
            input.SelectAll();
            list.ContainerFromIndex(0)!.Focus();
            window.KeyPress(Key.V, RawInputModifiers.Control, PhysicalKey.V, "v");
            Dispatcher.UIThread.RunJobs();
            Assert.AreEqual("pasted", input.Text);
            Assert.IsTrue(input.IsFocused);
        });
    }

    [TestMethod]
    [DataRow("Light")]
    [DataRow("Dark")]
    public async Task SearchLabels_LanguageChanges_RefreshesImageActionsAndResultTypes(string themeName)
    {
        await RunAsync((window, model, _) =>
        {
            var previousLanguage = Lang.Current.Language;
            var assembly = typeof(ImagePin).Assembly;
            var needsRegistration = !Lang.Current.Keys.Contains("lang.kitopiaex.extract_text");
            try
            {
                if (needsRegistration) Lang.Current.RegisterAssembly(assembly);
                Lang.Current.UseLanguage("zh-CN");
                var theme = themeName == "Light" ? ThemeVariant.Light : ThemeVariant.Dark;
                Application.Current!.RequestedThemeVariant = theme;
                window.RequestedThemeVariant = theme;
                using var image = new Mat(1, 1, MatType.CV_8UC4);
                PluginOverall.SearchWindowInputDataIdentifies["Kitopia"] =
                [
                    (_, _) => [new InputData { InputType = InputType.图像, Data = image }]
                ];
                // OCR is suggested by name; the three plugin actions are suggested by the image input.
                model.ProcessInputData("kitopia/ocr", InputDataAnalyzeTimeFlags.InputChanged);
                var registry = ServiceManager.RequiredServices.GetRequiredService<IActionRegistry>();
                var actions = model.Items.Where(item => item.ActionId is not null).ToArray();
                CollectionAssert.AreEquivalent(new[] { "kitopia/ocr", "kitopiaex/image-pin",
                    "kitopiaex/save-captured-image", "kitopiaex/image-compression" },
                    actions.Select(item => item.ActionId).ToArray());
                var quickAccess = new SearchViewItem { ItemDisplayName = "My 文档", IconSymbol = 0xF6EC };
                model.PinnedItems.Add(quickAccess);
                model.ShowPinnedItems = true;
                var types = new[] { FileType.数学运算, FileType.PDF文档, FileType.Word文档, FileType.图像 };
                var names = new[] { "=103", "English document.pdf", "我的文档.docx", "Photo.png" };
                for (var i = 0; i < types.Length; i++)
                    model.Items.Add(new SearchViewItem { ItemDisplayName = names[i], FileType = types[i], IconSymbol = 0xF6EC });
                Dispatcher.UIThread.RunJobs();
                var buttons = window.FindControl<ListBox>("PinnedList")!.GetVisualDescendants()
                    .OfType<Button>().Where(button => button.Name == "PinnedItem").ToArray();
                var labels = buttons.Select(button => button.GetVisualDescendants().OfType<TextBlock>()
                    .Single(label => label.FontSize == 12)).ToArray();
                var resultButtons = window.FindControl<ListBox>("dataGrid")!.GetVisualDescendants()
                    .OfType<Button>().Where(button => button.Name == "Item").ToArray();
                var actionLabels = actions.Select(item => resultButtons
                    .Single(button => ReferenceEquals(button.CommandParameter, item))
                    .GetVisualDescendants().OfType<TextBlock>().Single(label => label.Classes.Contains("search-item-title")))
                    .ToArray();
                var subtitles = window.FindControl<ListBox>("dataGrid")!.GetVisualDescendants()
                    .OfType<SearchItemSubtitle>().ToArray();
                Assert.HasCount(1, labels);
                Assert.HasCount(4, actionLabels);
                Assert.HasCount(8, subtitles);
                foreach (var language in new[] { "zh-CN", "en-US", "zh-CN" })
                {
                    Lang.Current.UseLanguage(language);
                    Dispatcher.UIThread.RunJobs();
                    Assert.AreSame(quickAccess, model.PinnedItems.Single());
                    Assert.AreEqual("My 文档", labels[0].Text);
                    for (var i = 0; i < actions.Length; i++)
                    {
                        var action = registry.Find(actions[i].ActionId!)!;
                        Assert.AreEqual(Lang.Get(action.Definition.Name), string.Concat(actionLabels[i].Inlines!.OfType<Run>().Select(run => run.Text)));
                        Assert.IsNotNull(actions[i].ActionValues);
                    }
                    var saveIndex = Array.FindIndex(actions, item => item.ActionId == "kitopiaex/save-captured-image");
                    var saveAction = registry.Find(actions[saveIndex].ActionId!)!;
                    Assert.AreEqual(language == "en-US" ? "Save image locally" : "保存图像到本地",
                        Lang.Get(saveAction.Definition.Name));
                    var calculation = model.Items.Single(item => item.ItemDisplayName == names[0]);
                    Assert.AreEqual(language == "en-US" ? "Calculations" : "数学运算",
                        subtitles.Single(label => ReferenceEquals(label.DataContext, calculation)).Text);
                    for (var i = 0; i < types.Length; i++)
                    {
                        var item = model.Items.Single(candidate => candidate.ItemDisplayName == names[i]);
                        Assert.AreEqual(Lang.Get(types[i]),
                            subtitles.Single(label => ReferenceEquals(label.DataContext, item)).Text);
                    }
                    CollectionAssert.IsSubsetOf(names, model.Items.Select(item => item.ItemDisplayName).ToArray());
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                }
            }
            finally
            {
                if (needsRegistration) Lang.Current.UnregisterAssembly(assembly.GetName().Name!);
                Lang.Current.UseLanguage(previousLanguage);
            }
            return Task.CompletedTask;
        }, registerImageActions: true);
    }

    [TestMethod]
    public async Task SearchItemSubtitle_RecyclingAndLanguageChanges_PreservesUsageAndReleasesSubscriptions()
    {
        await RunAsync((_, _, _) =>
        {
            var previousLanguage = Lang.Current.Language;
            var previousServices = ServiceManager.Services;
            var usage = new SubtitleUsageService();
            using var services = new ServiceCollection().AddSingleton<IProcessUsageService>(usage).BuildServiceProvider();
            ServiceManager.Services = services;
            ConfigManger.Config!.showProcessUsageInSearch = true;
            ConfigManger.Config.showProcessCpuUsage = true;
            ConfigManger.Config.showProcessMemoryUsage = true;
            var item = new SearchViewItem { ItemDisplayName = "My app", OnlyKey = @"C:\sample.exe", FileType = FileType.应用程序 };
            var label = new SearchItemSubtitle { DataContext = item };
            var host = new Window { Content = label };
            try
            {
                Lang.Current.UseLanguage("en-US");
                host.Show();
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(1, usage.SubscriberCount);
                Assert.AreEqual("Applications · CPU 12.5% · Memory 64 MB", label.Text);
                Lang.Current.UseLanguage("zh-CN");
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual("应用程序 · CPU 12.5% · 内存 64 MB", label.Text);
                label.DataContext = new SearchViewItem { ItemDisplayName = "Document.pdf", FileType = FileType.PDF文档 };
                Assert.AreEqual("PDF 文档", label.Text);
                label.DataContext = null;
                Assert.AreEqual(string.Empty, label.Text);
                label.DataContext = item;
                Assert.AreEqual(1, usage.SubscriberCount);
                host.Content = null;
                Assert.AreEqual(0, usage.SubscriberCount);
                Lang.Current.UseLanguage("en-US");
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual("应用程序 · CPU 12.5% · 内存 64 MB", label.Text);
                host.Content = label;
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(1, usage.SubscriberCount);
                Assert.AreEqual("Applications · CPU 12.5% · Memory 64 MB", label.Text);
            }
            finally
            {
                host.Close();
                ServiceManager.Services = previousServices;
                Lang.Current.UseLanguage(previousLanguage);
                Assert.AreEqual(0, usage.SubscriberCount);
            }
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    [DataRow("Light")]
    [DataRow("Dark")]
    public async Task ClipboardImage_ExplicitPaste_ShowsContentAndSurvivesTypingWithoutRereading(string themeName)
    {
        using var image = new Mat(40, 80, MatType.CV_8UC4, new OpenCvSharp.Scalar(48, 140, 220, 255));
        var clipboard = new SearchClipboard { Image = image };
        await RunAsync((window, model, _) =>
        {
            var theme = themeName == "Light" ? ThemeVariant.Light : ThemeVariant.Dark;
            Application.Current!.RequestedThemeVariant = theme;
            window.RequestedThemeVariant = theme;
            Assert.AreEqual(0, clipboard.Reads, "Opening search must not inspect the clipboard.");
            model.Search = "query";
            model.Search = string.Empty;
            Dispatcher.UIThread.RunJobs();
            Assert.AreEqual(0, clipboard.Reads);
            Assert.IsEmpty(model.InputDatas);

            var input = window.FindControl<TextBox>("tx")!;
            input.Focus();
            window.KeyPress(Key.V, RawInputModifiers.Control, PhysicalKey.V, "v");
            Dispatcher.UIThread.RunJobs();
            var pasted = model.InputDatas.Single();
            Assert.AreEqual(InputType.图像, pasted.InputType);
            Assert.HasCount(3, model.Items);
            CollectionAssert.AreEquivalent(new[] { "kitopiaex/image-pin", "kitopiaex/save-captured-image",
                "kitopiaex/image-compression" }, model.Items.Select(item => item.ActionId).ToArray());
            Assert.IsEmpty(model.PinnedItems);
            foreach (var action in model.Items)
            {
                Assert.AreSame(pasted.Data, action.ActionValues!["image"]);
                Assert.AreSame(pasted, ((IReadOnlyList<InputData>)action.ActionValues["inputs"]!).Single());
            }
            var reads = clipboard.Reads;
            clipboard.Image = null;
            model.Search = "query";
            Dispatcher.UIThread.RunJobs();
            Assert.AreSame(pasted, model.InputDatas.Single(item => item.InputType == InputType.图像));
            Assert.AreEqual(reads, clipboard.Reads);

            var chips = window.FindControl<ItemsControl>("InputContentChips")!;
            var chip = chips.GetVisualDescendants().OfType<SearchInputChip>().First();
            var surface = chip.FindControl<Border>("ChipSurface")!;
            var thumbnail = chip.FindControl<Image>("Thumbnail")!;
            var removeChip = chip.FindControl<Button>("RemoveInputButton")!;
            Assert.AreEqual(32, surface.Bounds.Width);
            Assert.AreEqual(32, surface.Bounds.Height);
            Assert.IsNotNull(thumbnail.Source);
            Assert.IsNull(chip.FindControl<TextBlock>("ContentName"));
            Assert.IsNull(ToolTip.GetTip(surface));
            var removePosition = removeChip.TranslatePoint(default, chip)!.Value;
            Assert.IsTrue(removePosition.X >= 0
                          && removePosition.Y >= 0
                          && removePosition.X + removeChip.Bounds.Width <= chip.Bounds.Width
                          && removePosition.Y + removeChip.Bounds.Height <= chip.Bounds.Height,
                "Corner remove badge must remain inside the chip bounds without clipping.");
            Assert.IsTrue(chips.Bounds.Width <= 240);
            var chipBounds = chip.TranslatePoint(default, input)!.Value;
            Assert.IsTrue(chipBounds.X >= 0 && chipBounds.X + chip.Bounds.Width < input.Bounds.Width);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();

            input.Focus();
            input.CaretIndex = input.Text!.Length;
            window.KeyPress(Key.Back, RawInputModifiers.None, PhysicalKey.Backspace, null);
            Dispatcher.UIThread.RunJobs();
            Assert.AreEqual("quer", input.Text, "Backspace with text must edit the query, not remove an attachment.");
            Assert.AreSame(pasted, model.PastedInputs.Single());
            Assert.AreEqual(reads, clipboard.Reads);

            model.Search = string.Empty;
            Dispatcher.UIThread.RunJobs();
            input.Focus();
            Assert.IsTrue(input.IsFocused);
            Assert.AreEqual(string.Empty, input.Text);
            window.KeyPress(Key.Back, RawInputModifiers.None, PhysicalKey.Backspace, null);
            Dispatcher.UIThread.RunJobs();
            Assert.IsEmpty(model.InputDatas.Where(item => item.InputType == InputType.图像));
            Assert.IsEmpty(model.PastedInputs);
            Assert.AreEqual(reads, clipboard.Reads);
            Assert.IsEmpty(model.PinnedItems);

            clipboard.Image = image;
            input.Paste();
            Dispatcher.UIThread.RunJobs();
            Assert.IsTrue(model.InputDatas.Any(item => item.InputType == InputType.图像));
            window.Hide();
            window.Show();
            Dispatcher.UIThread.RunJobs();
            Assert.IsFalse(model.InputDatas.Any(item => item.InputType == InputType.图像));
            return Task.CompletedTask;
        }, clipboard: clipboard, registerBuiltIns: true, registerImageActions: true);
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(3)]
    [DataRow(4)]
    public Task ImagePin_StridedCapture_OwnsBgraPixelsUntilClose(int channels) =>
        HeadlessTest.RunAsync(async () =>
        {
            using var parent = new Mat(42, 84, MatType.CV_8UC(channels), OpenCvSharp.Scalar.All(0));
            using var source = parent.SubMat(new OpenCvSharp.Rect(2, 1, 80, 40));
            source.SetTo(new OpenCvSharp.Scalar(12, 34, 56, 78));
            var capture = new ScreenCaptureResult
            {
                Source = source, Info = new ScreenCaptureInfo { RequestRect = new PluginCore.Rect(10, 20, 80, 40) }
            };
            global::KitopiaEx.ImagePin.ImagePin? pin = null;
            using var opened = Window.WindowOpenedEvent.AddClassHandler<Window>((sender, _) =>
            {
                if (sender is global::KitopiaEx.ImagePin.ImagePin pinned) pin = pinned;
            });
            Image target;
            WriteableBitmap bitmap;
            try
            {
                await new ImagePin().ExecuteAsync(new ActionContext(ActionOrigin.ScreenCapture,
                    new Dictionary<string, object?> { ["capture"] = capture }));
                Assert.IsNotNull(pin);
                target = pin.FindControl<Image>("Image")!;
                bitmap = (WriteableBitmap)target.Source!;
                Assert.AreEqual(new PixelSize(80, 40), bitmap.PixelSize);
                source.SetTo(OpenCvSharp.Scalar.All(0));
                using var buffer = bitmap.Lock();
                using var pixels = Mat.WrapPixelData(40, 80, MatType.CV_8UC4, buffer.Address, buffer.RowBytes);
                var expected = channels switch
                {
                    1 => new OpenCvSharp.Vec4b(12, 12, 12, 255),
                    3 => new OpenCvSharp.Vec4b(12, 34, 56, 255),
                    _ => new OpenCvSharp.Vec4b(12, 34, 56, 78)
                };
                Assert.AreEqual(expected, pixels.At<OpenCvSharp.Vec4b>(0, 0));
                Assert.AreEqual(expected, pixels.At<OpenCvSharp.Vec4b>(39, 79));
            }
            finally { pin?.Close(); }
            Assert.IsNull(target.Source);
            Assert.Throws<ObjectDisposedException>(() => { using var buffer = bitmap.Lock(); });
            Assert.IsFalse(source.IsDisposed);
        });

    [TestMethod]
    public async Task ClipboardImage_PinQueuedBeforeRemoval_ContextRetainsInputUntilExecutionCompletes()
    {
        using var image = new Mat(40, 80, MatType.CV_8UC4, new OpenCvSharp.Scalar(48, 140, 220, 255));
        var clipboard = new SearchClipboard { Image = image };
        await RunAsync(async (window, model, _) =>
        {
            var registry = ServiceManager.RequiredServices.GetRequiredService<IActionRegistry>();
            global::KitopiaEx.ImagePin.ImagePin? pin = null;
            using var opened = Window.WindowOpenedEvent.AddClassHandler<Window>((sender, _) =>
            {
                if (sender is global::KitopiaEx.ImagePin.ImagePin pinned) pin = pinned;
            });
            try
            {
                Assert.IsTrue(model.PasteClipboardInput());
                Dispatcher.UIThread.RunJobs();
                var pasted = model.InputDatas.Single();
                var action = model.Items.Single(item => item.ActionId == "kitopiaex/image-pin");
                var context = new ActionContext(ActionOrigin.Search, action.ActionValues);
                var execution = registry.ExecuteAsync(action.ActionId!, context);
                Assert.IsFalse(execution.IsCompleted);
                Assert.IsNull(pin);
                window.Hide();
                Assert.IsEmpty(model.PastedInputs);
                // Empty-query input refresh is normally queued; flush the model without running the pin callback.
                model.LoadLastImmediately();
                Assert.IsEmpty(model.InputDatas);
                Assert.AreSame(pasted, context.GetValue<IReadOnlyList<InputData>>("inputs")!.Single(),
                    "The queued context must retain the input owner, not only its borrowed Mat.");
                var pastedImage = pasted.Data as Mat;
                Assert.IsNotNull(pastedImage);
                Assert.IsFalse(pastedImage.IsDisposed,
                    "Removing an input must not dispose an image still owned by an executing context.");
                Dispatcher.UIThread.RunJobs();
                await execution;
                Assert.IsNotNull(pin);
                pasted.Dispose();
                Assert.AreSame(pastedImage, pasted.Data);
                Assert.IsTrue(pastedImage.IsDisposed);
                Assert.AreEqual(80 / pin.DesktopScaling, pin.Width);
                Assert.AreEqual(40 / pin.DesktopScaling, pin.Height);
                Assert.AreEqual(new PixelSize(80, 40), ((Bitmap)pin.FindControl<Image>("Image")!.Source!).PixelSize);
            }
            finally
            {
                pin?.Close();
            }
        }, clipboard: clipboard, registerImageActions: true);
    }

    [TestMethod]
    [DataRow("report 1.txt", false)]
    [DataRow("README", true)]
    [DataRow(null, false)]
    public async Task Search_TypedPath_OffersFileAndContainingFolderOrDirectory(string? name, bool quoted)
    {
        var directory = Directory.CreateTempSubdirectory("Kitopia Search.v1-");
        var folder = directory.FullName;
        var path = name is null ? folder : Path.Combine(folder, name);
        try
        {
            if (name is not null) File.WriteAllText(path, "test");
            var clipboard = new SearchClipboard { Files = [Path.GetTempPath()] };
            await RunAsync(CheckPathAsync, clipboard: clipboard, registerBuiltIns: true);
        }
        finally { directory.Delete(true); }

        async Task CheckPathAsync(SearchWindow window, SearchWindowViewModel model, SearchServicesProxy itemTool)
        {
            var input = window.FindControl<TextBox>("tx")!;
            if (quoted)
            {
                input.Paste();
                Assert.HasCount(1, model.PastedInputs);
            }
            input.Text = quoted ? $"\"{path}\"" : path;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (model.Items.Count == 0 && sw.ElapsedMilliseconds < 3000)
            {
                await Task.Delay(20);
                Dispatcher.UIThread.RunJobs();
            }

            var rows = model.ItemsViewList;
            CollectionAssert.AreEqual(name is null ? new[] { folder } : new[] { path, folder },
                rows.Select(item => item.OnlyKey).ToArray());
            Assert.AreSame(rows[0], model.SelectedItem);
            Assert.AreEqual(FileType.文件夹, rows[^1].FileType);
            Assert.AreEqual(Lang.Format("lang.kitopia.messages.open_folder_value", directory.Name), rows[^1].ItemDisplayName);
            if (name is not null)
            {
                Assert.AreEqual(FileType.文件, rows[0].FileType);
                Assert.AreEqual(Lang.Format("lang.kitopia.messages.open_file_value", name), rows[0].ItemDisplayName);
            }
            var registry = ServiceManager.RequiredServices.GetRequiredService<IActionRegistry>();
            foreach (var row in rows)
            {
                Assert.AreEqual("kitopia/search/path", row.ActionId);
                Assert.AreEqual(row.OnlyKey, row.ActionValues!["path"]);
            }
            await registry.ExecuteAsync(rows[0].ActionId!, new ActionContext(ActionOrigin.Search, rows[0].ActionValues));
            var opened = await itemTool.Opened.Task.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.AreEqual(path, opened.OnlyKey);
            Assert.AreEqual(rows[0].FileType, opened.FileType);
            Assert.IsNull(opened.ActionId);
            if (name is not null) Assert.AreEqual(folder, opened.StartDirectory);

            var missing = Path.Combine(folder, "missing.txt");
            input.Text = missing;
            sw.Restart();
            while (!model.Items.Any(item => item.OnlyKey == missing) && sw.ElapsedMilliseconds < 3000)
            {
                await Task.Delay(20);
                Dispatcher.UIThread.RunJobs();
            }
            Assert.IsTrue(model.Items.Any(item => item.OnlyKey == missing && item.FileType == FileType.便签));
            Assert.IsFalse(model.Items.Any(item => item.ActionId == "kitopia/search/path"));
        }
    }

    [TestMethod]
    public async Task Search_MathExpression_ShowsResultAndCopiesOnExecute()
    {
        var clipboard = new SearchClipboard();
        await RunAsync(async (window, model, _) =>
        {
            ConfigManger.Config.enableSemanticSearch = true;
            var input = window.FindControl<TextBox>("tx")!;
            input.Text = "1+2*3";
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (model.Items.Count == 0 && sw.ElapsedMilliseconds < 3000)
            {
                await Task.Delay(20);
                Dispatcher.UIThread.RunJobs();
            }

            var row = model.ItemsViewList[0];
            Assert.AreEqual("kitopia/search/math", row.ActionId);
            Assert.AreEqual("=7", row.ItemDisplayName);
            Assert.AreEqual(FileType.数学运算, row.FileType);
            Assert.AreEqual("1+2*3", row.OnlyKey);
            Assert.AreSame(row, model.SelectedItem);
            Assert.IsFalse(model.IsSemanticSearchPending);
            var infoConverter = new Kitopia.Desktop.Converter.SearchWindow.SearchItemToInfo();
            Assert.AreEqual(Lang.Format("lang.kitopia.messages.copy_value_to_clipboard", "7"),
                infoConverter.Convert([row], typeof(string), null, System.Globalization.CultureInfo.InvariantCulture));

            var indexProxy = (SearchServicesProxy)ServiceManager.RequiredServices.GetRequiredService<IIndexService>();
            await Task.Delay(180);
            Dispatcher.UIThread.RunJobs();
            Assert.AreEqual(0, indexProxy.SemanticSearchCount);

            var notifications = (SearchServicesProxy)ServiceManager.RequiredServices
                .GetRequiredService<PluginCore.Notifications.INotificationService>();
            var registry = ServiceManager.RequiredServices.GetRequiredService<IActionRegistry>();
            await registry.ExecuteAsync(row.ActionId!, new ActionContext(ActionOrigin.Search, row.ActionValues));
            Assert.AreEqual("7", clipboard.WrittenText);
            Assert.AreEqual(1, notifications.NotificationCount);

            input.Text = "1/0";
            sw.Restart();
            while (!model.Items.Any(item => item.OnlyKey == "1/0") && sw.ElapsedMilliseconds < 3000)
            {
                await Task.Delay(20);
                Dispatcher.UIThread.RunJobs();
            }

            var invalidRow = model.ItemsViewList[0];
            Assert.AreEqual("kitopia/search/math", invalidRow.ActionId);
            Assert.AreEqual(Lang.Get("lang.kitopia.invalid_expression"), invalidRow.ItemDisplayName);
            Assert.AreEqual(FileType.数学运算, invalidRow.FileType);
            Assert.IsNull(infoConverter.Convert([invalidRow], typeof(string), null,
                System.Globalization.CultureInfo.InvariantCulture));
            await registry.ExecuteAsync(invalidRow.ActionId!,
                new ActionContext(ActionOrigin.Search, invalidRow.ActionValues));
            Assert.AreEqual("7", clipboard.WrittenText);
            Assert.AreEqual(1, notifications.NotificationCount);
        }, clipboard: clipboard, registerBuiltIns: true);
    }

    [TestMethod]
    public async Task Search_UrlAndCommandActions_RespectRankingSemanticSuppressionAndPlatformSupport()
    {
        await RunAsync(async (window, model, _) =>
        {
            ConfigManger.Config.enableSemanticSearch = true;
            var input = window.FindControl<TextBox>("tx")!;
            var indexProxy = (SearchServicesProxy)ServiceManager.RequiredServices.GetRequiredService<IIndexService>();
            var shellProxy = (SearchServicesProxy)ServiceManager.RequiredServices.GetRequiredService<IDesktopShell>();
            var registry = ServiceManager.RequiredServices.GetRequiredService<IActionRegistry>();
            shellProxy.ThrowOnShellOpen = false;
            shellProxy.CanRunCommand = true;

            input.Text = "github.com/Maklith/Kitopia";
            await WaitForSearchAsync(model, () => model.Items.Any(item => item.ActionId == "kitopia/search/url"));
            var urlRow = model.ItemsViewList[0];
            Assert.AreEqual("kitopia/search/url", urlRow.ActionId);
            Assert.AreEqual(FileType.URL, urlRow.FileType);
            Assert.AreEqual("https://github.com/Maklith/Kitopia", urlRow.OnlyKey);
            Assert.AreEqual(Lang.Format("lang.kitopia.messages.open_website_value", "https://github.com/Maklith/Kitopia"),
                urlRow.ItemDisplayName);
            Assert.IsFalse(model.IsSemanticSearchPending);
            await Task.Delay(180);
            Dispatcher.UIThread.RunJobs();
            Assert.AreEqual(0, indexProxy.SemanticSearchCount);

            await registry.ExecuteAsync(urlRow.ActionId!, new ActionContext(ActionOrigin.Search, urlRow.ActionValues));
            Assert.AreEqual("https://github.com/Maklith/Kitopia", shellProxy.ShellOpen.Path);

            input.Text = "ping 127.0.0.1";
            await WaitForSearchAsync(model, () => model.Items.Any(item => item.ActionId == "kitopia/search/command"));
            var commandRow = model.ItemsViewList[0];
            Assert.AreEqual("kitopia/search/command", commandRow.ActionId);
            Assert.AreEqual(FileType.命令, commandRow.FileType);
            Assert.AreEqual("ping 127.0.0.1", commandRow.OnlyKey);
            Assert.AreEqual(Lang.Format("lang.kitopia.messages.run_command_value", "ping 127.0.0.1"),
                commandRow.ItemDisplayName);
            Assert.IsFalse(model.IsSemanticSearchPending);
            await Task.Delay(180);
            Dispatcher.UIThread.RunJobs();
            Assert.AreEqual(0, indexProxy.SemanticSearchCount);

            await registry.ExecuteAsync(commandRow.ActionId!,
                new ActionContext(ActionOrigin.Search, commandRow.ActionValues));
            Assert.AreEqual("ping 127.0.0.1", shellProxy.ExecutedCommand);

            var gitEntry = new SearchEntry { OnlyKey = "git-bash-app", DisplayName = "Git Bash", FileType = FileType.应用程序 };
            indexProxy.Results = [new SearchIndexResult(gitEntry, 1, null)];
            input.Text = "git";
            await WaitForSearchAsync(model, () =>
                model.Items.Any(item => item.OnlyKey == "git-bash-app") &&
                model.Items.Any(item => item.ActionId == "kitopia/search/command"));
            Assert.AreEqual("git-bash-app", model.ItemsViewList[0].OnlyKey);
            Assert.AreEqual("kitopia/search/command", model.ItemsViewList[1].ActionId);
            Assert.IsFalse(model.IsSemanticSearchPending);

            indexProxy.Results = [];
            shellProxy.CanRunCommand = false;
            var commandAction = registry.Find("kitopia/search/command")!;
            Assert.IsFalse(commandAction.GetAvailability(new ActionContext(ActionOrigin.Search)).IsAvailable);
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
                registry.ExecuteAsync("kitopia/search/command",
                    new ActionContext(ActionOrigin.Search, new Dictionary<string, object?> { ["command"] = "git" })).AsTask());

            input.Text = "ping 127.0.0.1";
            await WaitForSearchAsync(model, () => model.Items.Any(item => item.FileType == FileType.便签));
            Assert.IsFalse(model.Items.Any(item => item.ActionId == "kitopia/search/command"));
        }, registerBuiltIns: true);

        static async Task WaitForSearchAsync(SearchWindowViewModel model, Func<bool> predicate)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (!predicate() && sw.ElapsedMilliseconds < 3000)
            {
                await Task.Delay(20);
                Dispatcher.UIThread.RunJobs();
            }
            Assert.IsTrue(predicate(), "Timed out waiting for search results.");
        }
    }

    [TestMethod]
    public void OpenFolder_UsesPlatformParentOrRootAsWorkingDirectory()
    {
        var previousServices = ServiceManager.Services;
        var shell = DispatchProxy.Create<IDesktopShell, SearchServicesProxy>();
        using var services = new ServiceCollection().AddSingleton(shell).BuildServiceProvider();
        try
        {
            ServiceManager.Services = services;
            var tool = new SearchItemTool(shell, DispatchProxy.Create<IIndexService, SearchServicesProxy>(),
                DispatchProxy.Create<IIndexMaintenanceService, SearchServicesProxy>(), new ActionRegistry(services),
                new SearchClipboard(), DispatchProxy.Create<PluginCore.Notifications.INotificationService, SearchServicesProxy>());
            var root = Path.GetPathRoot(Path.GetTempPath())!;
            foreach (var path in new[] { root, Path.Combine(root, "one", "two").Replace('\\', '/') })
            {
                var item = new SearchViewItem { ItemDisplayName = path, OnlyKey = path, FileType = FileType.文件夹 };
                Assert.ThrowsExactly<OperationCanceledException>(() => tool.OpenFile(item));
                var (target, workingDirectory) = ((SearchServicesProxy)shell).ShellOpen;
                Assert.AreEqual(path, target);
                Assert.AreEqual(path == root ? root : Path.Combine(root, "one"), workingDirectory);
            }
            var commandItem = new SearchViewItem { ItemDisplayName = "ping", OnlyKey = "ping 127.0.0.1", FileType = FileType.命令 };
            tool.OpenFile(commandItem);
            Assert.AreEqual("ping 127.0.0.1", ((SearchServicesProxy)shell).ExecutedCommand);
        }
        finally { ServiceManager.Services = previousServices; }
    }

    [TestMethod]
    public async Task ClipboardFiles_Backspace_RemovesWholePasteBatchesInFiloOrder()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"kitopia-search-paste-batches-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var first = Path.Combine(directory, "first.txt");
        var second = Path.Combine(directory, "second.txt");
        var third = Path.Combine(directory, "third.txt");
        File.WriteAllText(first, "first");
        File.WriteAllText(second, "second");
        File.WriteAllText(third, "third");
        var clipboard = new SearchClipboard { Files = [first, second] };
        try
        {
            await RunAsync((window, model, _) =>
            {
                var input = window.FindControl<TextBox>("tx")!;
                input.Paste();
                Dispatcher.UIThread.RunJobs();
                CollectionAssert.AreEqual(new[] { first, second }, model.PastedInputs.Select(item => item.Data).ToArray());

                clipboard.Files = [third];
                input.Paste();
                Dispatcher.UIThread.RunJobs();
                CollectionAssert.AreEqual(new[] { first, second, third }, model.PastedInputs.Select(item => item.Data).ToArray());

                input.Focus();
                Assert.IsTrue(input.IsFocused);
                window.KeyPress(Key.Back, RawInputModifiers.None, PhysicalKey.Backspace, null);
                Dispatcher.UIThread.RunJobs();
                CollectionAssert.AreEqual(new[] { first, second }, model.PastedInputs.Select(item => item.Data).ToArray(),
                    "Backspace must remove every item from the most recent paste batch together.");

                window.KeyPress(Key.Back, RawInputModifiers.None, PhysicalKey.Backspace, null);
                Dispatcher.UIThread.RunJobs();
                Assert.IsEmpty(model.PastedInputs, "A second Backspace must remove the preceding paste batch.");
                Assert.IsEmpty(model.InputDatas);
                return Task.CompletedTask;
            }, clipboard: clipboard);
        }
        finally { Directory.Delete(directory, true); }
    }

    [TestMethod]
    public async Task ClipboardFiles_Paste_ShowsShellIconsAndPreservesDirectoryTextPaste()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"kitopia-search-paste-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var first = Path.Combine(directory, "report.txt");
        var second = Path.Combine(directory, "README");
        var extraFiles = Enumerable.Range(0, 7).Select(index => Path.Combine(directory, $"extra-{index}.txt")).ToArray();
        File.WriteAllText(first, "first");
        File.WriteAllText(second, "second");
        foreach (var path in extraFiles) File.WriteAllText(path, "extra");
        using var image = new Mat(2, 2, MatType.CV_8UC4);
        var clipboard = new SearchClipboard { Image = image };
        try
        {
            await RunAsync(async (window, model, _) =>
            {
                PluginOverall.SearchWindowInputDataAnalyzers["Kitopia"] = [];
                var iconService = (SearchServicesProxy)ServiceManager.RequiredServices.GetRequiredService<IAppToolService>();
                iconService.CreateFileIcon = _ => new WriteableBitmap(new PixelSize(16, 16), new Vector(96, 96),
                    PixelFormat.Bgra8888, AlphaFormat.Premul);
                var input = window.FindControl<TextBox>("tx")!;
                clipboard.Files = [first, first, second, directory, Path.Combine(directory, "missing"), .. extraFiles];
                input.Paste();
                Dispatcher.UIThread.RunJobs();
                var expectedPaths = new[] { first, second, directory }.Concat(extraFiles).ToArray();
                CollectionAssert.AreEqual(expectedPaths, model.InputDatas.Select(item => item.Data).ToArray());
                var chips = window.FindControl<ItemsControl>("InputContentChips")!;
                Assert.HasCount(expectedPaths.Length, chips.GetVisualDescendants().OfType<SearchInputChip>());
                var files = chips.GetVisualDescendants().OfType<SearchInputChip>().ToArray();
                CollectionAssert.AreEqual(expectedPaths, files.Select(file => ToolTip.GetTip(file.FindControl<Border>("ChipSurface")!)).ToArray());
                Assert.IsTrue(files.All(file => file.FindControl<Image>("FileIcon")!.Source is WriteableBitmap));
                Assert.IsNull(files[0].FindControl<TextBlock>("ContentName"));
                var firstSurface = files[0].FindControl<Border>("ChipSurface")!;
                var secondSurface = files[1].FindControl<Border>("ChipSurface")!;
                Assert.IsTrue(secondSurface.TranslatePoint(default, firstSurface)!.Value.X >= firstSurface.Bounds.Width,
                    "Attachment chips must not overlap each other.");
                var firstRemove = files[0].FindControl<Button>("RemoveInputButton")!;
                var removePos = firstRemove.TranslatePoint(default, files[0])!.Value;
                Assert.IsTrue(removePos.X >= 0
                              && removePos.Y >= 0
                              && removePos.X + firstRemove.Bounds.Width <= files[0].Bounds.Width
                              && removePos.Y + firstRemove.Bounds.Height <= files[0].Bounds.Height,
                    "Corner remove badge must remain inside the chip bounds without clipping.");
                var secondSurfacePos = secondSurface.TranslatePoint(default, files[0])!.Value;
                Assert.IsTrue(removePos.X + firstRemove.Bounds.Width <= secondSurfacePos.X,
                    "Corner remove badge must not overlap the adjacent chip.");
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                var scroll = chips.GetVisualAncestors().OfType<ScrollViewer>().Single();
                scroll.Offset = new Vector(scroll.Extent.Width, 0);
                Dispatcher.UIThread.RunJobs();
                var lastSurface = files[^1].FindControl<Border>("ChipSurface")!;
                var lastRight = lastSurface.TranslatePoint(default, scroll)!.Value.X + lastSurface.Bounds.Width;
                Assert.IsTrue(scroll.Extent.Width > scroll.Viewport.Width, "The fixture must exercise horizontal scrolling.");
                Assert.IsTrue(lastRight <= scroll.Viewport.Width, "The last icon must remain visible at the scroll end.");

                scroll.Offset = new Vector(0, 0);
                Dispatcher.UIThread.RunJobs();

                var removeButtons = chips.GetVisualDescendants().OfType<Button>().Where(button => button.Name == "RemoveInputButton").ToArray();
                Assert.HasCount(expectedPaths.Length, removeButtons);
                Assert.IsTrue(removeButtons.All(button => button.Focusable));
                Assert.IsTrue(AutomationProperties.GetName(removeButtons[0])!.Contains(first));
                Assert.IsFalse(string.Equals(AutomationProperties.GetName(removeButtons[0]), AutomationProperties.GetName(removeButtons[1]), StringComparison.Ordinal));
                var remove = removeButtons[0];
                remove.Focus();
                Assert.IsTrue(remove.IsFocused);
                window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
                window.KeyRelease(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
                Dispatcher.UIThread.RunJobs();
                Assert.HasCount(expectedPaths.Length - 1, model.InputDatas);
                Assert.HasCount(expectedPaths.Length - 1, chips.GetVisualDescendants().OfType<SearchInputChip>());
                var reads = clipboard.Reads;
                model.Search = "query";
                model.Search = string.Empty;
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(reads, clipboard.Reads);
                Assert.HasCount(expectedPaths.Length - 1, model.InputDatas);
                clipboard.Files = [];
                clipboard.Image = null;
                await window.Clipboard!.SetTextAsync("https://example.com");
                input.Paste();
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual("https://example.com", input.Text);
                Assert.IsTrue(model.InputDatas.Any(item => item.InputType == InputType.网址));
                Assert.HasCount(expectedPaths.Length - 1, chips.GetVisualDescendants().OfType<SearchInputChip>());

                window.ShowDirectorySearch(directory, string.Empty, new PixelRect(0, 0, 1200, 800));
                Dispatcher.UIThread.RunJobs();
                Assert.IsFalse(chips.IsEffectivelyVisible);
                clipboard.Files = [first];
                reads = clipboard.Reads;
                await window.Clipboard!.SetTextAsync("folder query");
                input.Paste();
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual("folder query", input.Text);
                Assert.AreEqual(reads, clipboard.Reads, "Directory search must keep ordinary text-paste semantics.");
            }, clipboard: clipboard, registerBuiltIns: true);
        }
        finally { Directory.Delete(directory, true); }
    }

    [TestMethod]
    public async Task Search_LaptopWithManyResults_ScrollsWithinScreenLimit()
    {
        await RunAsync((window, model, _) =>
        {
            var screen = window.Screens.Primary!;
            var originalScaling = screen.Scaling;
            var originalArea = screen.WorkingArea;
            var scalingProperty = typeof(Screen).GetProperty(nameof(Screen.Scaling))!;
            var areaProperty = typeof(Screen).GetProperty(nameof(Screen.WorkingArea))!;
            const double scaling = 1.5;
            try
            {
                window.Hide();
                scalingProperty.SetValue(screen, scaling);
                areaProperty.SetValue(screen, new PixelRect(0, 0, 1920, 1040));
                window.SetRenderScaling(scaling);
                window.Show();
                Dispatcher.UIThread.RunJobs();
                for (var i = 0; i < 60; i++)
                    model.Items.Add(new SearchViewItem { ItemDisplayName = $"搜索结果 {i + 1}", IconSymbol = 0xF6EC });
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(SizeToContent.Height, window.SizeToContent);
                Assert.IsTrue(window.Bounds.Height * scaling <= 1040 * 0.6 + 1);
                var results = window.FindControl<ListBox>("dataGrid")!;
                var scroll = results.GetVisualDescendants().OfType<ScrollViewer>().First();
                Assert.IsTrue(scroll.Extent.Height > scroll.Viewport.Height);
                window.FindControl<TextBox>("tx")!.Focus();
                window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
                window.KeyPress(Key.End, RawInputModifiers.None, PhysicalKey.End, null);
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(59, results.SelectedIndex);
                Assert.IsTrue(scroll.Offset.Y > 0, "Results beyond the height limit must remain reachable.");

                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            }
            finally
            {
                scalingProperty.SetValue(screen, originalScaling);
                areaProperty.SetValue(screen, originalArea);
                window.SetRenderScaling(originalScaling);
            }
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public async Task ShortcutNavigation_Overflow_ScrollsSelectionIntoViewAndOpensMenu()
    {
        await RunAsync((window, model, _) =>
        {
            var input = window.FindControl<TextBox>("tx")!;
            var shortcuts = window.FindControl<ListBox>("PinnedList")!;
            for (var i = 0; i < 14; i++)
                model.PinnedItems.Add(new SearchViewItem { ItemDisplayName = $"Shortcut with a long name {i}", IconSymbol = 0xF6EC });
            model.ShowPinnedItems = true;
            Dispatcher.UIThread.RunJobs();
            input.Focus();
            window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            for (var i = 1; i < model.PinnedItems.Count; i++)
                window.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, null);
            Dispatcher.UIThread.RunJobs();
            Assert.AreEqual(13, shortcuts.SelectedIndex);
            var scroll = shortcuts.GetVisualDescendants().OfType<ScrollViewer>().First();
            Assert.IsGreaterThan(0, scroll.Offset.X);
            var container = shortcuts.ContainerFromIndex(13)!;
            var bounds = container.Bounds;
            var position = container.TranslatePoint(default, shortcuts)!.Value;
            Assert.IsGreaterThanOrEqualTo(0, position.X);
            Assert.IsLessThanOrEqualTo(shortcuts.Bounds.Width, position.X + bounds.Width);

            foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
            {
                Application.Current!.RequestedThemeVariant = theme;
                window.RequestedThemeVariant = theme;
                Dispatcher.UIThread.RunJobs();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            }

            window.KeyPress(Key.F10, RawInputModifiers.Shift, PhysicalKey.F10, null);
            var button = container.GetVisualDescendants().OfType<Button>().First();
            Assert.IsTrue(button.ContextFlyout!.IsOpen);
            button.ContextFlyout.Hide();
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task EmptySearchLayout_HistoryAndSuggestions_UsesConfiguredLayoutAndSelection(bool vertical)
    {
        await RunAsync(async (window, model, services) =>
        {
            var config = ConfigManger.Config!;
            var index = (SearchServicesProxy)ServiceManager.RequiredServices.GetRequiredService<IIndexService>();
            var paths = new[] { @"C:\Apps\Pinned.exe", @"C:\Documents\Recent.pdf", @"C:\Documents\Older.docx" };
            index.Results = paths.Select((path, i) => new SearchIndexResult(new SearchEntry
            {
                OnlyKey = path, DisplayName = $"History {i}", FileType = FileType.文件, IconSymbol = 0xF6EC
            }, 1, null)).ToArray();
            config.alwayShows.Add(paths[0]);
            config.maxHistory = 3;
            for (var i = 0; i < paths.Length; i++)
                config.lastOpens[paths[i]] = new HistoryItem { AccessTimes = [DateTime.Now.AddDays(-i)] };
            var mini = new SearchViewItem
            {
                ItemDisplayName = "Clipboard shortcut", OnlyKey = "mini-action", ShowAsMiniApp = true, IconSymbol = 0xF6EC
            };
            var suggestion = new SearchViewItem
            {
                ItemDisplayName = "Clipboard suggestion", OnlyKey = "row-action", IconSymbol = 0xF6EC
            };
            PluginOverall.SearchWindowInputDataAnalyzers["Kitopia"] =
            [
                (() => InputDataAnalyzeTimeFlags.InputEmpty, _ => [suggestion, mini])
            ];

            model.LoadLast();
            Dispatcher.UIThread.RunJobs();
            var input = window.FindControl<TextBox>("tx")!;
            var results = window.FindControl<ListBox>("dataGrid")!;
            var shortcuts = window.FindControl<ListBox>("PinnedList")!;
            CollectionAssert.AreEqual(vertical ? new[] { "mini-action", "row-action", paths[0], paths[1], paths[2] } : new[] { "row-action" },
                model.Items.Select(item => item.OnlyKey).ToArray());
            CollectionAssert.AreEqual(vertical ? Array.Empty<string>() : new[] { "mini-action", paths[0], paths[1], paths[2] },
                model.PinnedItems.Select(item => item.OnlyKey).ToArray());
            Assert.AreEqual(!vertical, shortcuts.IsEffectivelyVisible);
            Assert.IsTrue(input.IsFocused);
            Assert.AreSame(mini, model.SelectedPinnedItem ?? model.SelectedItem);
            Assert.AreEqual(vertical ? 0 : -1, results.SelectedIndex);
            Assert.AreEqual(vertical ? -1 : 0, shortcuts.SelectedIndex);

            window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            var list = vertical ? results : shortcuts;
            Assert.AreEqual(1, list.SelectedIndex);
            Assert.IsTrue(list.IsKeyboardFocusWithin);
            window.KeyPress(Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp, null);
            Assert.AreEqual(0, list.SelectedIndex);
            window.KeyPress(Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp, null);
            Assert.IsTrue(input.IsFocused);
            window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            var selected = (SearchViewItem)list.SelectedItem!;
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            Assert.AreSame(selected, await services.Opened.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        }, initiallyVerticalEmptyResults: vertical);
    }

    [TestMethod]
    public async Task EmptySearchLayout_SettingQueryAndPinChanges_KeepsOneVisibleCopy()
    {
        await RunAsync(async (window, model, _) =>
        {
            var config = ConfigManger.Config!;
            var index = (SearchServicesProxy)ServiceManager.RequiredServices.GetRequiredService<IIndexService>();
            const string path = @"C:\Documents\History.pdf";
            index.Results = [new SearchIndexResult(new SearchEntry
            {
                OnlyKey = path, DisplayName = "History document", FileType = FileType.文件, IconSymbol = 0xF6EC
            }, 1, null)];
            config.lastOpens[path] = new HistoryItem { AccessTimes = [DateTime.Now] };
            var mini = new SearchViewItem { ItemDisplayName = "Clipboard shortcut", ShowAsMiniApp = true, IconSymbol = 0xF6EC };
            PluginOverall.SearchWindowInputDataAnalyzers["Kitopia"] =
            [
                (() => InputDataAnalyzeTimeFlags.InputEmpty | InputDataAnalyzeTimeFlags.InputChanged, _ => [mini])
            ];
            model.LoadLast();
            Dispatcher.UIThread.RunJobs();
            var shortcuts = window.FindControl<ListBox>("PinnedList")!;
            Assert.HasCount(2, model.PinnedItems);
            Assert.IsEmpty(model.Items);

            config.verticalEmptySearchResults = true;
            config.OnConfigChanged(this, nameof(KitopiaConfig.verticalEmptySearchResults), true);
            Dispatcher.UIThread.RunJobs();
            Assert.IsEmpty(model.PinnedItems);
            Assert.IsFalse(shortcuts.IsEffectivelyVisible);
            Assert.HasCount(2, model.Items);

            foreach (var pinned in new[] { true, false })
            {
                model.PinCommand.Execute(model.Items.Single(item => item.OnlyKey == path));
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(pinned, config.alwayShows.Contains(path));
                Assert.AreEqual(pinned, model.Items.Single(item => item.OnlyKey == path).IsPined);
                Assert.HasCount(2, model.Items);
                Assert.IsEmpty(model.PinnedItems);
                Assert.IsFalse(shortcuts.IsEffectivelyVisible);
            }

            model.Search = "history";
            await model.ActiveSearchTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(0, index.SemanticSearchCount);
            Dispatcher.UIThread.RunJobs();
            Assert.IsFalse(model.Items.Contains(mini), "Nonmatching Mini suggestions must not bypass search ranking.");
            Assert.IsEmpty(model.PinnedItems);
            Assert.IsFalse(shortcuts.IsEffectivelyVisible);
            Assert.IsTrue(model.Items.Any(item => item.OnlyKey == path));

            model.Search = string.Empty;
            Dispatcher.UIThread.RunJobs();
            Assert.IsEmpty(model.PinnedItems);
            Assert.IsFalse(shortcuts.IsEffectivelyVisible);
            Assert.HasCount(2, model.Items);
            Assert.AreSame(mini, model.SelectedItem);

            config.verticalEmptySearchResults = false;
            config.OnConfigChanged(this, nameof(KitopiaConfig.verticalEmptySearchResults), false);
            Dispatcher.UIThread.RunJobs();
            Assert.IsEmpty(model.Items);
            Assert.HasCount(2, model.PinnedItems);
            Assert.IsTrue(shortcuts.IsEffectivelyVisible);
            Assert.AreSame(mini, model.SelectedPinnedItem);

            model.Search = " ";
            for (var i = 0; i < 100 && !model.Items.Contains(mini); i++)
            {
                await Task.Delay(20);
                Dispatcher.UIThread.RunJobs();
            }
            Assert.IsEmpty(model.PinnedItems, "Whitespace is a non-empty search context, not quick access.");
            Assert.IsTrue(model.Items.Contains(mini));
        });
    }

    [TestMethod]
    [DataRow("Light")]
    [DataRow("Dark")]
    public async Task EmptySearchLayout_OverflowAndLanguageChanges_ScrollsLocalizedRows(string themeName)
    {
        await RunAsync((window, model, _) =>
        {
            var previousLanguage = Lang.Current.Language;
            var assembly = typeof(ImagePin).Assembly;
            var needsRegistration = !Lang.Current.Keys.Contains("lang.kitopiaex.extract_text");
            try
            {
                if (needsRegistration) Lang.Current.RegisterAssembly(assembly);
                var theme = themeName == "Light" ? ThemeVariant.Light : ThemeVariant.Dark;
                Application.Current!.RequestedThemeVariant = theme;
                window.RequestedThemeVariant = theme;
                var config = ConfigManger.Config!;
                var index = (SearchServicesProxy)ServiceManager.RequiredServices.GetRequiredService<IIndexService>();
                config.maxHistory = 30;
                index.Results = Enumerable.Range(0, 30).Select(i => new SearchIndexResult(new SearchEntry
                {
                    OnlyKey = $@"C:\Documents\Projects\A long directory name for search layout verification\History document {i}.pdf",
                    DisplayName = $"History document {i}.pdf", FileType = FileType.PDF文档, IconSymbol = 0xF6EC
                }, 1, null)).ToArray();
                for (var i = 0; i < index.Results.Count; i++)
                    config.lastOpens[index.Results[i].Source.OnlyKey] = new HistoryItem { AccessTimes = [DateTime.Now.AddDays(-i)] };
                using var image = new Mat(1, 1, MatType.CV_8UC4);
                PluginOverall.SearchWindowInputDataIdentifies["Kitopia"] =
                [
                    (_, _) => [new InputData { InputType = InputType.图像, Data = image }]
                ];
                model.LoadLast();
                Dispatcher.UIThread.RunJobs();
                var results = window.FindControl<ListBox>("dataGrid")!;
                var scroll = results.GetVisualDescendants().OfType<ScrollViewer>().First();
                Assert.HasCount(33, model.Items);
                Assert.IsEmpty(model.PinnedItems);
                Assert.IsFalse(window.FindControl<ListBox>("PinnedList")!.IsEffectivelyVisible);
                Assert.IsTrue(scroll.Extent.Height > scroll.Viewport.Height);
                Assert.IsTrue(scroll.Extent.Width <= scroll.Viewport.Width + 1);
                var first = results.ContainerFromIndex(0)!;
                var second = results.ContainerFromIndex(1)!;
                Assert.IsTrue(second.Bounds.Y >= first.Bounds.Bottom);
                var actionKeys = model.Items.Take(3).Select(item => item.OnlyKey).ToArray();
                CollectionAssert.AreEquivalent(new[] { "kitopiaex/image-pin/0", "kitopiaex/save-captured-image/0",
                    "kitopiaex/image-compression/0" }, actionKeys);
                for (var i = 0; i < actionKeys.Length; i++)
                {
                    var item = model.Items[i];
                    Assert.AreEqual(item.ActionId + "/0", item.OnlyKey);
                    Assert.AreSame(image, item.ActionValues!["image"]);
                    var action = results.ContainerFromIndex(i)!;
                    Assert.IsTrue(action.GetVisualDescendants().OfType<PinButton>().Single().IsVisible);
                    model.PinCommand.Execute(item);
                    Dispatcher.UIThread.RunJobs();
                }
                CollectionAssert.AreEquivalent(actionKeys, config.alwayShows,
                    "Action suggestions now have stable keys and support pinning.");
                Assert.IsTrue(results.ContainerFromIndex(3)!.GetVisualDescendants().OfType<PinButton>().Single().IsVisible);
                first = results.ContainerFromIndex(0)!;

                foreach (var language in new[] { "zh-CN", "en-US" })
                {
                    Lang.Current.UseLanguage(language);
                    Dispatcher.UIThread.RunJobs();
                    var title = first.GetVisualDescendants().OfType<TextBlock>()
                        .Single(label => label.Classes.Contains("search-item-title"));
                    var actionId = model.Items[0].ActionId;
                    Assert.IsNotNull(actionId);
                    var action = ServiceManager.RequiredServices.GetRequiredService<IActionRegistry>().Find(actionId);
                    Assert.IsNotNull(action);
                    Assert.AreEqual(Lang.Get(action.Definition.Name),
                        string.Concat(title.Inlines!.OfType<Run>().Select(run => run.Text)));
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                }

                window.FindControl<TextBox>("tx")!.Focus();
                window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
                window.KeyPress(Key.End, RawInputModifiers.None, PhysicalKey.End, null);
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(model.Items.Count - 1, results.SelectedIndex);
                Assert.IsTrue(scroll.Offset.Y > 0);
                var last = results.ContainerFromIndex(results.SelectedIndex)!;
                var path = last.GetVisualDescendants().OfType<TextBlock>()
                    .Single(label => label.Classes.Contains("search-item-path"));
                Assert.AreEqual(model.Items[^1].OnlyKey, path.Text);
                Assert.IsTrue(path.Bounds.Width > 0);
            }
            finally
            {
                if (needsRegistration) Lang.Current.UnregisterAssembly(assembly.GetName().Name!);
                Lang.Current.UseLanguage(previousLanguage);
            }
            return Task.CompletedTask;
        }, initiallyVerticalEmptyResults: true, registerImageActions: true);
    }

    [TestMethod]
    public async Task SearchWindow_NonEverythingSearch_RetainsItemsUntilBackgroundResultsArrive_AndBatchesHighlightRuns()
    {
        await RunAsync(async (window, model, _) =>
        {
            var index = (SearchServicesProxy)ServiceManager.RequiredServices.GetRequiredService<IIndexService>();
            index.Results =
            [
                new SearchIndexResult(new SearchEntry { DisplayName = "AlphaTool", OnlyKey = "C:/alpha.exe", FileType = FileType.应用程序 }, 10, [true, false, false, false, false, true, false, false, false])
            ];
            model.Search = "a";
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (model.Items.Count == 0 && sw.ElapsedMilliseconds < 2000)
            {
                await Task.Delay(20);
                Dispatcher.UIThread.RunJobs();
            }
            Assert.AreEqual(1, model.Items.Count);

            index.Results =
            [
                new SearchIndexResult(new SearchEntry { DisplayName = "BetaApp", OnlyKey = "C:/beta.exe", FileType = FileType.应用程序 }, 10, [true, true, false, false, false, false, false])
            ];
            model.Search = "be";
            Assert.AreEqual(1, model.Items.Count);

            sw.Restart();
            while ((model.Items.Count != 1 || model.Items[0].OnlyKey != "C:/beta.exe") && sw.ElapsedMilliseconds < 2000)
            {
                await Task.Delay(20);
                Dispatcher.UIThread.RunJobs();
            }
            Assert.AreEqual("C:/beta.exe", model.Items[0].OnlyKey);

            var converter = new Kitopia.Desktop.Converter.SearchWindow.ItemNameMatchCtr();
            var batched = (InlineCollection)converter.Convert([model.Items[0].ItemDisplayName, model.Items[0]], typeof(InlineCollection), null, System.Globalization.CultureInfo.InvariantCulture)!;
            Assert.AreEqual(2, batched.Count);
            Assert.AreEqual("Be", ((Run)batched[0]).Text);
            Assert.AreEqual("taApp", ((Run)batched[1]).Text);

            var emptyItem = new SearchViewItem { ItemDisplayName = string.Empty, PinyinItem = [] };
            var emptyRuns = (InlineCollection)converter.Convert([string.Empty, emptyItem], typeof(InlineCollection), null, System.Globalization.CultureInfo.InvariantCulture)!;
            Assert.AreEqual(1, emptyRuns.Count);
        });
    }

    [TestMethod]
    public async Task SearchWindow_LoadLastImmediately_AndSearchFilters_HaveNoPointlessTransitions()
    {
        await RunAsync((window, model, _) =>
        {
            var index = (SearchServicesProxy)ServiceManager.RequiredServices.GetRequiredService<IIndexService>();
            index.Results =
            [
                new SearchIndexResult(new SearchEntry { DisplayName = "PinnedOne", OnlyKey = "C:/pinned1.exe", FileType = FileType.应用程序 }, 0, null),
                new SearchIndexResult(new SearchEntry { DisplayName = "RecentOne", OnlyKey = "C:/recent1.exe", FileType = FileType.应用程序 }, 0, null)
            ];
            ConfigManger.Config!.alwayShows = ["C:/pinned1.exe"];
            ConfigManger.Config.lastOpens["C:/recent1.exe"] = new HistoryItem { AccessTimes = [DateTime.Now] };

            model.DirectorySearchPath = @"C:\Temp";
            model.Search = "abc";
            window.Hide();
            window.Show();
            // Directory-search reset must populate history synchronously inside Show() before Dispatcher jobs run.
            Assert.AreEqual(2, model.PinnedItems.Count);
            Assert.AreEqual("C:/pinned1.exe", model.PinnedItems[0].OnlyKey);
            Assert.AreEqual("C:/recent1.exe", model.PinnedItems[1].OnlyKey);
            Assert.AreEqual(0, model.Items.Count);
            Dispatcher.UIThread.RunJobs();

            var everythingGrid = window.GetVisualDescendants().OfType<EverythingFileListControl>().Single();
            var semanticIndicator = window.FindControl<Border>("SemanticSearchIndicator")!;
            Assert.IsFalse(semanticIndicator.Classes.Contains("kitopia-enter-slide-left"));
            Assert.IsTrue(everythingGrid.Transitions is null || everythingGrid.Transitions.Count == 0);
            Assert.IsFalse(window.Styles.OfType<Style>().Any(style => style.Animations.Count > 0),
                "SearchWindow styles must not attach entrance or pane animations.");
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task WindowSuggestions_KeepWindowTypeAndIcon_AndStayOutOfEmptyHistory(bool verticalHistory)
    {
        await RunAsync(async (window, model, _) =>
        {
            var previousPluginServices = PluginCore.Kitopia.ServiceProvider;
            var services = ServiceManager.RequiredServices;
            PluginCore.Kitopia.ServiceProvider = services;
            try
            {
                var registry = services.GetRequiredService<IActionRegistry>();
                registry.Register(new WindowSwitcherAction());
                Assert.IsTrue(registry.GetActions(ActionSurface.Search).Any(action => action.Definition.Id == "kitopiaex/window-switcher"));
                Assert.IsTrue(IndexService.MatchesPinyinText("Editor - first", "editor"));
                var windowTool = (SearchServicesProxy)services.GetRequiredService<IWindowTool>();
                windowTool.Windows =
                [
                    new WindowInfo { Title = "Editor - first", Hwnd = (nint)11, ModuleFileName = "editor.exe" },
                    new WindowInfo { Title = "Editor - second", Hwnd = (nint)22, ModuleFileName = "editor.exe" },
                    new WindowInfo { Title = "Browser", Hwnd = (nint)33, ModuleFileName = "browser.exe" },
                    new WindowInfo { Title = "置顶窗口", Hwnd = (nint)44, ModuleFileName = "pin.exe" },
                    new WindowInfo { Title = "", Hwnd = (nint)55, ModuleFileName = "hidden.exe" }
                ];
                using var icon = new WriteableBitmap(new PixelSize(16, 16), new Vector(96, 96),
                    PixelFormat.Bgra8888, AlphaFormat.Premul);
                windowTool.WindowIcon = icon;
                var index = (SearchServicesProxy)services.GetRequiredService<IIndexService>();
                index.Results = [new SearchIndexResult(new SearchEntry
                {
                    OnlyKey = "C:/history.exe", DisplayName = "History app", FileType = FileType.应用程序
                }, 1, null)];
                ConfigManger.Config!.lastOpens["C:/history.exe"] = new HistoryItem { AccessTimes = [DateTime.Now] };

                model.LoadLast();
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(0, windowTool.WindowEnumerationCount,
                    "Loading history must not enumerate live window suggestions.");
                Assert.IsFalse(model.Items.Concat(model.PinnedItems).Any(item => item.ActionId == "kitopiaex/window-switcher"));
                CollectionAssert.AreEqual(new[] { "C:/history.exe" },
                    model.Items.Concat(model.PinnedItems).Select(item => item.OnlyKey).ToArray());
                model.ProcessInputData("  ", InputDataAnalyzeTimeFlags.InputChanged);
                Assert.AreEqual(0, windowTool.WindowEnumerationCount);

                model.Search = "EDITOR";
                for (var i = 0; i < 100 && model.Items.Count(item => item.ActionId == "kitopiaex/window-switcher") < 2; i++)
                {
                    await Task.Delay(20);
                    Dispatcher.UIThread.RunJobs();
                }
                Assert.AreEqual(1, windowTool.WindowEnumerationCount, "Search suggestions should enumerate live windows once.");
                Assert.AreEqual(2, index.LastTransientSearchDisplayNames.Count,
                    string.Join(" | ", index.LastTransientSearchDisplayNames));
                var windows = model.Items.Where(item => item.ActionId == "kitopiaex/window-switcher").ToArray();
                Assert.HasCount(2, windows);
                Assert.IsFalse(windowTool.WindowEnumerationOnUiThread,
                    "Live window enumeration must not run on the UI thread during query suggestions.");
                CollectionAssert.AreEquivalent(new[] { "kitopiaex/window-switcher/11", "kitopiaex/window-switcher/22" },
                    windows.Select(item => item.OnlyKey).ToArray());
                foreach (var item in windows)
                {
                    Assert.AreEqual(FileType.窗口, item.FileType);
                    Assert.AreEqual(0, item.IconSymbol, "Window results must show HWND icons, not the action glyph.");
                    Assert.IsFalse(item.ShowAsMiniApp);
                    Assert.IsNotNull(item.GetIconAction);
                    Assert.AreSame(icon, item.GetIconAction(item));
                    Assert.AreEqual(item.ActionValues!["sourceWindow"], windowTool.LastIconWindow);
                }
                ConfigManger.Config!.showProcessUsageInSearch = false;
                var subtitle = new SearchItemSubtitle { DataContext = windows[0] };
                Assert.AreEqual(Lang.Get(FileType.窗口), subtitle.Text,
                    "Window rows must show the localized window subtitle.");

                var selected = windows[0];
                var tools = ActivatorUtilities.CreateInstance<SearchItemTool>(services);
                tools.OpenFile(selected);
                Assert.AreEqual(selected.ActionValues!["sourceWindow"], windowTool.ActivatedWindow);
                // Presentation type must never override the action's execution binding.
                selected.FileType = FileType.应用程序;
                tools.OpenFile(selected);
                Assert.AreEqual(selected.ActionValues["sourceWindow"], windowTool.ActivatedWindow);
                CollectionAssert.AreEqual(new[] { "C:/history.exe" }, ConfigManger.Config.lastOpens.Keys.ToArray());

                var enumerationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var releaseEnumeration = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                windowTool.BeforeWindowEnumeration = () =>
                {
                    enumerationStarted.TrySetResult();
                    releaseEnumeration.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
                };
                model.SelectedItem = selected;
                try
                {
                    model.Search = "zd";
                    await enumerationStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Dispatcher.UIThread.RunJobs();
                    var previousInput = ((IReadOnlyList<InputData>)selected.ActionValues!["inputs"]!).Single();
                    Assert.AreEqual("EDITOR", previousInput.Data, "Typing must not rewrite a retained action's input.");
                    Assert.AreEqual("zd", model.InputDatas.Single().Data);
                    Assert.AreNotSame(previousInput, model.InputDatas.Single());
                    Assert.IsFalse(model.Items.Concat(model.PinnedItems).Any(item => item.ActionId == "kitopiaex/window-switcher"),
                        "Old dynamic actions must be removed before the next query's suggestions are ready.");
                    Assert.AreNotSame(selected, model.SelectedItem,
                        "A pending query must not leave the old window action selected for execution.");
                }
                finally
                {
                    releaseEnumeration.TrySetResult();
                    windowTool.BeforeWindowEnumeration = null;
                }
                for (var i = 0; i < 100 && !model.Items.Any(item => item.OnlyKey == "kitopiaex/window-switcher/44"); i++)
                {
                    await Task.Delay(20);
                    Dispatcher.UIThread.RunJobs();
                }
                var pinyinWindow = model.Items.Single(item => item.ActionId == "kitopiaex/window-switcher");
                Assert.AreEqual("kitopiaex/window-switcher/44", pinyinWindow.OnlyKey);
                Assert.AreEqual("置顶窗口", pinyinWindow.ItemDisplayName);
                Assert.AreEqual(FileType.窗口, pinyinWindow.FileType);

                model.Search = string.Empty;
                Dispatcher.UIThread.RunJobs();
                Assert.IsFalse(model.Items.Concat(model.PinnedItems).Any(item => item.ActionId == "kitopiaex/window-switcher"));
                CollectionAssert.AreEqual(new[] { "C:/history.exe" },
                    model.Items.Concat(model.PinnedItems).Select(item => item.OnlyKey).ToArray());
            }
            finally
            {
                PluginCore.Kitopia.ServiceProvider = previousPluginServices;
            }
        }, initiallyVerticalEmptyResults: verticalHistory);
    }

    [TestMethod]
    public async Task WindowTopmostSuggestion_UsesBuiltInMiniAction()
    {
        await RunAsync((window, model, _) =>
        {
            var previousLanguage = Lang.Current.Language;
            Lang.Current.UseLanguage("zh-CN");
            try
            {
                var registry = ServiceManager.RequiredServices.GetRequiredService<IActionRegistry>();
                using var registration = registry.Register(KitopiaActions.Create()
                    .Single(action => action.Definition.Id == "kitopia/window-topmost"));

                foreach (var query in new[] { "窗口置顶", "ck", "zd" })
                {
                    model.ProcessInputData(query, InputDataAnalyzeTimeFlags.InputChanged);
                    Dispatcher.UIThread.RunJobs();
                    var topmostItems = model.Items.Concat(model.PinnedItems)
                        .Where(item => item.ActionId is "kitopia/window-topmost" or "kitopiaex/window-topmost")
                        .ToArray();
                    Assert.HasCount(1, topmostItems, $"Query '{query}' should return exactly one topmost action.");
                    Assert.AreEqual("kitopia/window-topmost", topmostItems[0].ActionId);
                    Assert.IsTrue(topmostItems[0].ShowAsMiniApp);
                    Assert.IsTrue(model.Items.Contains(topmostItems[0]),
                        "The matched mini action shares the ranked result list.");
                    Assert.IsFalse(model.PinnedItems.Contains(topmostItems[0]));
                    var results = window.FindControl<ListBox>("dataGrid")!;
                    var row = results.ContainerFromIndex(model.Items.IndexOf(topmostItems[0]))!;
                    var itemButton = row.GetVisualDescendants().OfType<Button>()
                        .Single(button => button.Name == "Item");
                    Assert.IsFalse(itemButton.Classes.Contains("mini"),
                        "Actions must render with standard row styling in the unified list.");
                    Assert.AreEqual(new Thickness(12, 6), itemButton.Padding);
                }
            }
            finally
            {
                Lang.Current.UseLanguage(previousLanguage);
            }

            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public async Task LocalizedActionSuggestion_SearchPinyin_HighlightsMatchedTextAndUsesStandardRowSizing()
    {
        await RunAsync(async (window, model, _) =>
        {
            var previousLanguage = Lang.Current.Language;
            Lang.Current.UseLanguage("zh-CN");
            try
            {
                var services = ServiceManager.RequiredServices;
                var index = (SearchServicesProxy)services.GetRequiredService<IIndexService>();
                index.CreateTransientCharMatches = (entry, query) =>
                    entry.OnlyKey == "kitopia/settings" && query == "sz"
                        ? [true, true, false, false, false]
                        : null;
                var registry = services.GetRequiredService<IActionRegistry>();
                using var registration = registry.Register(KitopiaActions.Create()
                    .Single(action => action.Definition.Id == "kitopia/settings"));

                model.Search = "sz";
                var sw = System.Diagnostics.Stopwatch.StartNew();
                while (!model.Items.Any(item => item.ActionId == "kitopia/settings") && sw.ElapsedMilliseconds < 2000)
                {
                    await Task.Delay(20);
                    Dispatcher.UIThread.RunJobs();
                }

                var settingsItem = model.Items.Single(item => item.ActionId == "kitopia/settings");
                CollectionAssert.AreEqual(new[] { true, true, false, false, false }, settingsItem.PinyinItem);

                var results = window.FindControl<ListBox>("dataGrid")!;
                var row = results.ContainerFromIndex(model.Items.IndexOf(settingsItem))!;
                var itemButton = row.GetVisualDescendants().OfType<Button>()
                    .Single(button => button.Name == "Item");
                Assert.IsFalse(itemButton.Classes.Contains("mini"));
                Assert.AreEqual(new Thickness(12, 6), itemButton.Padding);

                var icon = itemButton.GetVisualDescendants().OfType<FontIcon>()
                    .Single(fontIcon => fontIcon.Classes.Contains("search-item-icon"));
                Assert.AreEqual(48, icon.Width);
                Assert.AreEqual(48, icon.Height);

                var title = itemButton.GetVisualDescendants().OfType<TextBlock>()
                    .Single(textBlock => textBlock.Classes.Contains("search-item-title"));
                Assert.AreEqual(16, title.FontSize);
                Assert.IsNotNull(title.Inlines);
                Assert.HasCount(2, title.Inlines);
                var matchedRun = (Run)title.Inlines[0];
                var unmatchedRun = (Run)title.Inlines[1];
                Assert.AreEqual("设置", matchedRun.Text);
                Assert.AreSame(Brushes.OrangeRed, matchedRun.Foreground);
                Assert.AreEqual("与更新", unmatchedRun.Text);
                Assert.AreNotSame(Brushes.OrangeRed, unmatchedRun.Foreground);
                Assert.AreEqual(title.Foreground, unmatchedRun.Foreground);

                Lang.Current.UseLanguage("en-US");
                Dispatcher.UIThread.RunJobs();
                Assert.HasCount(1, title.Inlines);
                Assert.AreEqual(Lang.Get("lang.kitopia.settings_and_updates"), ((Run)title.Inlines[0]).Text);
            }
            finally
            {
                Lang.Current.UseLanguage(previousLanguage);
            }
        });
    }

    [TestMethod]
    public async Task SearchWindow_PendingSemanticSearch_HoldsPanelMinHeightUntilCleared()
    {
        await RunAsync((window, model, _) =>
        {
            var panel = window.FindControl<Panel>("SearchWindowPanel")!;
            var doc = new SearchViewItem
            {
                OnlyKey = @"C:\Reports\doc.pdf",
                ItemDisplayName = "Doc",
                FileType = FileType.PDF文档
            };
            model.Items.Clear();
            model.Items.Add(doc);
            model.SelectedItem = doc;
            model.IsPreviewMode = true;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var previewHeight = panel.Bounds.Height;
            Assert.IsGreaterThan(window.MinHeight, previewHeight,
                $"visible={window.IsVisible}, preview={model.IsPreviewMode}, classes={string.Join(",", window.Classes)}, panelMinH={panel.MinHeight}, winMaxH={window.MaxHeight}, winH={window.Bounds.Height}");
            Assert.AreEqual(window.MaxHeight, previewHeight, 1.0,
                $"visible={window.IsVisible}, preview={model.IsPreviewMode}, classes={string.Join(",", window.Classes)}, panelMinH={panel.MinHeight}, winMaxH={window.MaxHeight}, winH={window.Bounds.Height}");

            model.IsSemanticSearchPending = true;
            model.Items.Clear();
            model.Items.Add(new SearchViewItem { OnlyKey = "query", ItemDisplayName = "Note", FileType = FileType.便签 });
            model.IsPreviewMode = false;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.AreEqual(Math.Min(window.MaxHeight, Math.Max(window.MinHeight, previewHeight)), panel.MinHeight, 1.0);
            Assert.AreEqual(previewHeight, panel.Bounds.Height, 1.0);

            model.IsSemanticSearchPending = false;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.IsLessThan(previewHeight, panel.Bounds.Height);
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public async Task SearchWindow_ClearAndOvertype_HoldsPanelHeightDuringGraceWindowAndReleasesWhenSettled()
    {
        await RunAsync((window, model, _) =>
        {
            var panel = window.FindControl<Panel>("SearchWindowPanel")!;
            var doc = new SearchViewItem
            {
                OnlyKey = @"C:\Reports\doc.pdf",
                ItemDisplayName = "Doc",
                FileType = FileType.PDF文档
            };

            void ShowPreview()
            {
                model.Items.Clear();
                model.Items.Add(doc);
                model.SelectedItem = doc;
                model.IsPreviewMode = true;
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
            }

            void PumpFor(TimeSpan duration)
            {
                var frame = new DispatcherFrame();
                using var timer = DispatcherTimer.RunOnce(() => frame.Continue = false, duration);
                Dispatcher.UIThread.PushFrame(frame);
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
            }

            void WaitForSearch()
            {
                var task = model.ActiveSearchTask;
                if (!task.IsCompleted)
                {
                    var frame = new DispatcherFrame();
                    using var timeout = DispatcherTimer.RunOnce(() => frame.Continue = false, TimeSpan.FromSeconds(5));
                    task.ContinueWith(
                        _ => Dispatcher.UIThread.Post(() => frame.Continue = false),
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                    Dispatcher.UIThread.PushFrame(frame);
                }
                Assert.IsTrue(task.IsCompleted, "Timed out waiting for background search to settle.");
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
            }

            // Clearing from preview + short 1-char overtype must keep preview height across transient states.
            model.Search = "initial preview query";
            WaitForSearch();
            ShowPreview();
            var previewHeight = panel.Bounds.Height;
            Assert.AreEqual(window.MaxHeight, previewHeight, 1.0);

            model.IsSemanticSearchPending = true;
            model.Search = string.Empty;
            model.Items.Clear();
            model.Items.Add(new SearchViewItem { OnlyKey = "query", ItemDisplayName = "Note", FileType = FileType.便签 });
            model.IsPreviewMode = false;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.AreEqual(previewHeight, panel.Bounds.Height, 1.0);

            // Typing a 1-char non-semantic query keeps the held height instead of collapsing to the intermediate result.
            model.Search = "a";
            model.IsSemanticSearchPending = false;
            WaitForSearch();
            Assert.AreEqual(previewHeight, panel.Bounds.Height, 1.0);

            // Cancelling the grace window by entering semantic search holds until semantic settles, then releases immediately.
            model.IsSemanticSearchPending = true;
            PumpFor(TimeSpan.FromMilliseconds(450));
            Assert.AreEqual(previewHeight, panel.Bounds.Height, 1.0);
            model.IsSemanticSearchPending = false;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.IsLessThan(previewHeight, panel.Bounds.Height);

            // Clearing and stopping releases cleanly once the grace window elapses.
            model.Search = "second preview query";
            WaitForSearch();
            ShowPreview();
            model.Search = string.Empty;
            model.Items.Clear();
            model.IsPreviewMode = false;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.AreEqual(previewHeight, panel.Bounds.Height, 1.0);
            PumpFor(TimeSpan.FromMilliseconds(450));
            Assert.IsLessThan(previewHeight, panel.Bounds.Height);

            // Switching to Everything mode releases immediately without waiting for the grace window.
            model.Search = "third preview query";
            WaitForSearch();
            ShowPreview();
            model.Search = ">";
            model.Items.Clear();
            model.IsPreviewMode = false;
            model.IsEverythingMode = true;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.IsLessThan(previewHeight, panel.Bounds.Height);
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public async Task SearchWindowService_ShowOrHiddenSearchWindow_HidesOpenWindowWhenTriggeredAgain()
    {
        await RunAsync((window, _, itemTool) =>
        {
            var services = ServiceManager.RequiredServices;
            using var toggleServices = new ServiceCollection()
                .AddSingleton(window)
                .AddSingleton(services.GetRequiredService<IWindowTool>())
                .AddSingleton(services.GetRequiredService<IAppToolService>())
                .AddSingleton(services.GetRequiredService<IIndexService>())
                .AddSingleton(services.GetRequiredService<ISearchItemTool>())
                .AddSingleton(DispatchProxy.Create<IIndexMaintenanceService, SearchServicesProxy>())
                .BuildServiceProvider();
            var service = new SearchWindowService(toggleServices);

            window.Hide();
            Dispatcher.UIThread.RunJobs();
            Assert.IsFalse(window.IsVisible);

            service.ShowOrHiddenSearchWindow();
            Dispatcher.UIThread.RunJobs();
            Assert.IsTrue(window.IsVisible);

            service.ShowOrHiddenSearchWindow();
            Dispatcher.UIThread.RunJobs();
            Assert.IsFalse(window.IsVisible);
            return Task.CompletedTask;
        });
    }

    private static async Task RunAsync(Func<SearchWindow, SearchWindowViewModel, SearchServicesProxy, Task> test,
        bool initiallyBorderless = false, bool initiallyVerticalEmptyResults = false, SearchClipboard? clipboard = null,
        bool registerBuiltIns = false, bool registerImageActions = false)
    {
        ReactiveUI.Builder.RxAppBuilder.CreateReactiveUIBuilder().WithPlatformServices().BuildApp();
        await HeadlessTest.RunAsync(async () =>
        {
            // Other headless sessions can leave recipients owned by a disposed UI dispatcher.
            WeakReferenceMessenger.Default.Reset();
            var originalConfigs = ConfigManger.Configs;
            var originalServices = ServiceManager.Services;
            var originalTheme = Application.Current!.RequestedThemeVariant;
            var identifiers = PluginOverall.SearchWindowInputDataIdentifies.ToArray();
            var analyzers = PluginOverall.SearchWindowInputDataAnalyzers.ToArray();
            ConfigManger.Configs = new Dictionary<string, ConfigBase>
            {
                ["KitopiaConfig"] = new KitopiaConfig
                {
                    useEverythingForIndexing = false, enableSemanticSearch = false, semanticSearchDebounceMilliseconds = 100,
                    hideSearchWindowBorder = initiallyBorderless, verticalEmptySearchResults = initiallyVerticalEmptyResults
                }
            };
            PluginOverall.SearchWindowInputDataIdentifies.Clear();
            PluginOverall.SearchWindowInputDataAnalyzers.Clear();
            if (!registerBuiltIns)
            {
                PluginOverall.SearchWindowInputDataIdentifies["Kitopia"] = [];
                PluginOverall.SearchWindowInputDataAnalyzers["Kitopia"] = [];
            }
            var itemTool = DispatchProxy.Create<ISearchItemTool, SearchServicesProxy>();
            var collection = new ServiceCollection();
            if (registerBuiltIns) collection.AddDesktopPluginHost();
            else collection.AddSingleton<IActionRegistry, ActionRegistry>();
            if (registerImageActions)
                collection.AddSingleton(DispatchProxy.Create<IScreenCaptureManager, SearchServicesProxy>())
                    .AddSingleton(DispatchProxy.Create<IScreenCaptureWindow, SearchServicesProxy>());
            using var services = collection
                .AddSingleton(DispatchProxy.Create<IWindowTool, SearchServicesProxy>())
                .AddSingleton(DispatchProxy.Create<IAppToolService, SearchServicesProxy>())
                .AddSingleton(DispatchProxy.Create<IIndexService, SearchServicesProxy>())
                .AddSingleton(DispatchProxy.Create<IIndexMaintenanceService, SearchServicesProxy>())
                .AddSingleton(DispatchProxy.Create<IDesktopShell, SearchServicesProxy>())
                .AddSingleton(DispatchProxy.Create<PluginCore.Notifications.INotificationService, SearchServicesProxy>())
                .AddSingleton<IClipboardService>(clipboard ?? new SearchClipboard())
                .AddSingleton(itemTool).BuildServiceProvider();
            ServiceManager.Services = services;
            if (registerImageActions)
            {
                var registry = services.GetRequiredService<IActionRegistry>();
                registry.Register(new ImagePin());
                registry.Register(new SaveImageToFile());
                registry.Register(new ImageCompressionAction());
                // OcrAction is private; the built-in factory is the supported internal access point.
                if (!registerBuiltIns)
                    registry.Register(KitopiaActions.Create().Single(action => action.Definition.Id == "kitopia/ocr"));
            }
            var model = new SearchWindowViewModel(services.GetRequiredService<IIndexService>(),
                services.GetRequiredService<IIndexMaintenanceService>(),
                itemTool,
                clipboard: services.GetRequiredService<IClipboardService>(), actions: services.GetRequiredService<IActionRegistry>());
            var window = new SearchWindow { DataContext = model };
            window.Closing -= typeof(SearchWindow).GetMethod("Window_OnClosing", BindingFlags.Instance | BindingFlags.NonPublic)!
                .CreateDelegate<EventHandler<WindowClosingEventArgs>>(window);
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                await test(window, model, (SearchServicesProxy)itemTool);
            }
            finally
            {
                model.Search = string.Empty;
                Dispatcher.UIThread.RunJobs();
                window.Close();
                Dispatcher.UIThread.RunJobs();
                WeakReferenceMessenger.Default.UnregisterAll(window);
                model.FilePreview.Dispose();
                Application.Current!.RequestedThemeVariant = originalTheme;
                ServiceManager.Services = originalServices;
                ConfigManger.Configs = originalConfigs;
                PluginOverall.SearchWindowInputDataIdentifies.Clear();
                PluginOverall.SearchWindowInputDataAnalyzers.Clear();
                foreach (var pair in identifiers) PluginOverall.SearchWindowInputDataIdentifies[pair.Key] = pair.Value;
                foreach (var pair in analyzers) PluginOverall.SearchWindowInputDataAnalyzers[pair.Key] = pair.Value;
            }
            return true;
        });
    }

    private sealed class SearchClipboard : IClipboardService
    {
        public int Reads { get; private set; }
        public string? WrittenText { get; private set; }
        public Mat? Image { get; set; }
        public IReadOnlyList<string> Files { get; set; } = [];
        public bool HasText() { Reads++; return false; }
        public string? GetText() { Reads++; return null; }
        public bool SetText(string text) { WrittenText = text; return true; }
        public bool HasFiles() { Reads++; return Files.Count > 0; }
        public IReadOnlyList<string> GetFiles() { Reads++; return Files; }
        public bool HasImage() { Reads++; return Image is not null; }
        public Mat? GetImage() { Reads++; return Image?.Clone(); }
        public Task<bool> SetImageAsync(ScreenCaptureResult result) => throw new NotSupportedException();
    }

    private sealed class SubtitleUsageService : IProcessUsageService
    {
        public bool Enabled { get; set; }
        public event Action? Updated;
        public int SubscriberCount => Updated?.GetInvocationList().Length ?? 0;
        public void SetTargets(IEnumerable<string> processNames) { }
        public bool TryGet(string processName, out ProcessUsageSnapshot snapshot)
        {
            snapshot = new ProcessUsageSnapshot(processName, 12.5, 64 * 1024 * 1024);
            return true;
        }
    }

    private class SearchServicesProxy : DispatchProxy
    {
        public TaskCompletionSource<SearchViewItem> Opened { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IReadOnlyList<SearchIndexResult> Results { get; set; } = [];
        public Func<SearchEntry, string, bool[]?>? CreateTransientCharMatches { get; set; }
        public IReadOnlyList<string> LastTransientSearchDisplayNames { get; private set; } = [];
        public Func<string, Bitmap?>? CreateFileIcon { get; set; }
        public IReadOnlyList<WindowInfo> Windows { get; set; } = [];
        public Action? BeforeWindowEnumeration { get; set; }
        public int WindowEnumerationCount { get; private set; }
        public int SemanticSearchCount { get; private set; }
        public int NotificationCount { get; private set; }
        public bool WindowEnumerationOnUiThread { get; private set; }
        public Bitmap? WindowIcon { get; set; }
        public nint LastIconWindow { get; private set; }
        public (string Path, string? WorkingDirectory) ShellOpen { get; private set; }
        public bool ThrowOnShellOpen { get; set; } = true;
        public bool CanRunCommand { get; set; } = true;
        public string? ExecutedCommand { get; private set; }
        public nint ActivatedWindow { get; private set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == "get_" + nameof(IDesktopShell.CanRunCommand))
                return CanRunCommand;
            if (targetMethod.Name == nameof(IDesktopShell.RunCommand))
            {
                ExecutedCommand = (string)args![0]!;
                return null;
            }
            if (targetMethod.Name == nameof(IDesktopShell.Open))
            {
                ShellOpen = ((string)args![0]!, (string?)args[2]);
                // Stop at the shell boundary before SearchItemTool persists history.
                if (ThrowOnShellOpen) throw new OperationCanceledException();
                return null;
            }
            if (targetMethod.Name == nameof(IWindowTool.GetAllWindows))
            {
                WindowEnumerationCount++;
                WindowEnumerationOnUiThread |= Dispatcher.UIThread.CheckAccess();
                BeforeWindowEnumeration?.Invoke();
                return Windows;
            }
            if (targetMethod.Name == nameof(IWindowTool.GetWindowIcon))
            {
                LastIconWindow = (nint)args![0]!;
                return WindowIcon;
            }
            if (targetMethod.Name == nameof(IWindowTool.SetForegroundWindow))
            {
                ActivatedWindow = (nint)args![0]!;
                return null;
            }
            if (targetMethod.Name == nameof(IAppToolService.LoadIcon) && args?.Length == 2)
            {
                ((Action<Bitmap?>)args[1]!)(CreateFileIcon?.Invoke((string)args[0]!));
                return null;
            }
            if (targetMethod!.Name == nameof(IIndexService.TryGetValue))
            {
                var entry = Results.Select(result => result.Source).FirstOrDefault(entry => entry.OnlyKey == (string)args![0]!);
                args![1] = entry;
                return entry.OnlyKey is not null;
            }
            if (targetMethod.Name == nameof(ISearchItemTool.Pin))
            {
                var item = (SearchViewItem)args![0]!;
                item.IsPined = !ConfigManger.Config!.alwayShows.Contains(item.OnlyKey);
                if (item.IsPined) ConfigManger.Config.alwayShows.Insert(0, item.OnlyKey);
                else ConfigManger.Config.alwayShows.Remove(item.OnlyKey);
                return null;
            }
            if (targetMethod.Name == nameof(IIndexService.SearchPinyin) && args?.Length >= 4)
            {
                var query = args[0] as string ?? string.Empty;
                var transientEntries = args[3] as IReadOnlyList<SearchEntry> ?? [];
                LastTransientSearchDisplayNames = transientEntries.Select(entry => entry.DisplayName).ToArray();
                var transientResults = transientEntries
                    .Where(entry => IndexService.MatchesPinyinText(entry.DisplayName, query))
                    .Select((entry, index) => new SearchIndexResult(entry, 1d / (61 + index),
                        CreateTransientCharMatches?.Invoke(entry, query)));
                return Results.Concat(transientResults).ToArray();
            }
            if (targetMethod.Name == nameof(PluginCore.Notifications.INotificationService.NotifyAsync))
            {
                NotificationCount++;
                return Task.CompletedTask;
            }
            if (targetMethod.Name == nameof(IIndexService.SearchAsync))
            {
                SemanticSearchCount++;
                var pinyinResults = args?.Length >= 4 ? args[3] as IReadOnlyList<SearchIndexResult> : null;
                return Task.FromResult(pinyinResults is { Count: > 0 } ? pinyinResults : Results);
            }
            return targetMethod.Name switch
            {
                nameof(IWindowTool.MoveWindowToMouseScreenCenter) or nameof(IWindowTool.SetForegroundWindow)
                    or nameof(IAppToolService.LoadIcon) or nameof(IIndexMaintenanceService.RefreshWindowOpenEntries) => null,
                nameof(IIndexService.SearchPinyin) => Results,
                nameof(ISearchItemTool.OpenFile) => Opened.TrySetResult((SearchViewItem)args![0]!),
                _ => throw new NotSupportedException(targetMethod.Name)
            };
        }
    }
}
