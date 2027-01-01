using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Messaging;
using Kitopia.Desktop.Controls;
using Kitopia.Desktop.Controls.Capture;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.Services.Plugin;
using Kitopia.Desktop.Features.Utils;
using Kitopia.Desktop.Windows;
using Kitopia.Feature.Localization;
using Microsoft.Extensions.DependencyInjection;
using OpenCvSharp;
using PluginCore;
using PluginCore.Notifications;
using Vanara.PInvoke;
using Point = Avalonia.Point;
using Rect = Avalonia.Rect;
using Size = Avalonia.Size;
using Window = Avalonia.Controls.Window;

namespace KitopiaTest;

[TestClass]
[DoNotParallelize]
public sealed class ScreenCaptureSelectionInteractionTests
{
    [TestMethod]
    public Task CaptureActionTooltips_PluginMetadata_TranslateAndRefreshWithLanguage()
    {
        return RunSelectionTestAsync(window =>
        {
            var previousLanguage = Lang.Current.Language;
            var assembly = typeof(KitopiaEx.Config).Assembly;
            var needsRegistration = !Lang.Current.Keys.Contains("lang.kitopiaex.save_image_locally");
            var items = window.GetLogicalDescendants().OfType<ItemsControl>()
                .Single(control => control.ItemsSource is IEnumerable<IAction>);
            var previousItems = items.ItemsSource;
            try
            {
                if (needsRegistration) Lang.Current.RegisterAssembly(assembly);
                var actions = assembly.GetExportedTypes().Where(type => !type.IsAbstract &&
                        typeof(IAction).IsAssignableFrom(type))
                    .Select(type => (IAction)Activator.CreateInstance(type)!)
                    .Where(action => action.Definition.Surfaces.HasFlag(ActionSurface.ScreenCapture)).ToList();
                CollectionAssert.AreEquivalent(new[] { "kitopiaex/image-pin", "kitopiaex/save-captured-image",
                    "kitopiaex/qr-code", "kitopiaex/screenshot-translate", "kitopiaex/image-compression" },
                    actions.Select(action => action.Definition.Id).ToArray());
                var ocrType = typeof(KitopiaEx.CustomScenarioMethods.Ocr);
                Assert.IsFalse(typeof(IAction).IsAssignableFrom(ocrType));
                Assert.IsTrue(ocrType.GetMethod(nameof(KitopiaEx.CustomScenarioMethods.Ocr.OcrImg))!
                    .IsDefined(typeof(PluginCore.CustomScenario.Attribute.Scenario.ScenarioMethodAttribute), false));
                actions.Add(new TestCaptureAction());
                items.ItemsSource = actions;
                window.FindControl<Border>("ToolBar")!.IsVisible = true;
                Dispatcher.UIThread.RunJobs();
                var buttons = items.GetVisualDescendants().OfType<Button>().ToArray();
                Assert.HasCount(actions.Count, buttons);

                foreach (var language in new[] { "zh-CN", "en-US", "zh-CN" })
                {
                    Lang.Current.UseLanguage(language);
                    Dispatcher.UIThread.RunJobs();
                    foreach (var button in buttons)
                    {
                        var action = (IAction)button.DataContext!;
                        var tipTexts = GetToolTipTexts(button);
                        CollectionAssert.Contains(tipTexts, Lang.Get(action.Definition.Name),
                            $"{language} {action.Definition.Id} name: [{string.Join(" | ", tipTexts)}]");
                        CollectionAssert.Contains(tipTexts, Lang.Get(action.Definition.Description),
                            $"{language} {action.Definition.Id} desc: [{string.Join(" | ", tipTexts)}]");
                    }
                    var saveButton = buttons.Single(button =>
                        ((IAction)button.DataContext!).Definition.Id == "kitopiaex/save-captured-image");
                    var saveTipTexts = GetToolTipTexts(saveButton);
                    CollectionAssert.Contains(saveTipTexts, Lang.Get(((IAction)saveButton.DataContext!).Definition.Description));
                    CollectionAssert.Contains(GetToolTipTexts(buttons[^1]), "Custom plugin action");
                }
            }
            finally
            {
                items.ItemsSource = previousItems;
                if (needsRegistration) Lang.Current.UnregisterAssembly(assembly.GetName().Name!);
                Lang.Current.UseLanguage(previousLanguage);
            }
            return Task.CompletedTask;
        });
    }

    private static string[] GetToolTipTexts(Control control)
    {
        var tip = ToolTip.GetTip(control);
        if (tip is string text) return [text];
        if (tip is not Control tipControl) return [];
        var wasOpen = ToolTip.GetIsOpen(control);
        if (!wasOpen)
        {
            ToolTip.SetIsOpen(control, true);
            Dispatcher.UIThread.RunJobs();
        }
        try
        {
            return tipControl.GetVisualDescendants().OfType<TextBlock>()
                .Select(block => block.Text ?? string.Empty).ToArray();
        }
        finally
        {
            if (!wasOpen)
            {
                ToolTip.SetIsOpen(control, false);
                Dispatcher.UIThread.RunJobs();
            }
        }
    }

    [TestMethod]
    [DataRow(8d, 8d)]
    [DataRow(-8d, -8d)]
    [DataRow(8d, -8d)]
    [DataRow(-8d, 8d)]
    public Task PointerPressed_ThenShortDrag_PreviewsAndSavesExactPointerBounds(double deltaX, double deltaY)
    {
        return RunSelectionTestAsync(window =>
        {
            ScreenCaptureInfo? selected = null;
            window.SetToSelectMode(info => selected = info);
            var start = new Point(100, 100);
            var end = new Point(start.X + deltaX, start.Y + deltaY);
            var selectBox = window.FindControl<DraggableResizeableControl>("SelectBox")!;

            window.MouseMove(start);
            Dispatcher.UIThread.RunJobs();
            Assert.AreEqual(new Rect(30, 40, 600, 500), selectBox.ContentRect);

            window.MouseDown(start, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.AreEqual(new Rect(start, new Size(0, 0)), selectBox.ContentRect);
            Assert.IsFalse(selectBox.IsHitTestVisible);
            Assert.IsFalse(window.FindControl<Border>("ColorInspector")!.IsVisible);
            Assert.IsNull(selected);

            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            Dispatcher.UIThread.RunJobs();
            var expected = new Rect(start, end).Normalize();
            Assert.AreEqual(expected, selectBox.ContentRect);
            Assert.IsNull(selected);

            window.MouseUp(end, MouseButton.Left);
            Assert.IsTrue(selected.HasValue);
            Assert.AreEqual(ScreenCaptureType.屏幕, selected.Value.ScreenCaptureType);
            Assert.AreEqual(new PluginCore.Rect((int)expected.X, (int)expected.Y, 8, 8),
                selected.Value.RequestRect);
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    [DataRow(false, 0d)]
    [DataRow(true, 0d)]
    [DataRow(true, 1d)]
    public Task PointerPressed_ThenClick_SelectsWindow(bool hoverFirst, double jitter)
    {
        return RunSelectionTestAsync(window =>
        {
            ScreenCaptureInfo? selected = null;
            window.SetToSelectMode(info => selected = info);
            var start = new Point(100, 100);
            var end = new Point(start.X + jitter, start.Y + jitter);
            if (hoverFirst)
            {
                window.MouseMove(start);
                Dispatcher.UIThread.RunJobs();
            }

            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            Assert.IsNull(selected);
            window.MouseUp(end, MouseButton.Left);

            Assert.IsTrue(selected.HasValue);
            Assert.AreEqual(ScreenCaptureType.窗口, selected.Value.ScreenCaptureType);
            Assert.AreEqual(new PluginCore.Rect(30, 40, 600, 500), selected.Value.RequestRect);
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public Task PointerCaptureLost_DuringDrag_CancelsWithoutSavingAndAllowsNewSelection()
    {
        return RunSelectionTestAsync(window =>
        {
            ScreenCaptureInfo? selected = null;
            IPointer? pointer = null;
            window.SetToSelectMode(info => selected = info);
            window.AddHandler(InputElement.PointerPressedEvent, (_, e) => pointer = e.Pointer,
                RoutingStrategies.Tunnel);
            var start = new Point(100, 100);
            var end = new Point(120, 110);
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            Assert.IsNotNull(pointer);
            pointer.Capture(null);

            Assert.IsNull(selected);
            Assert.IsFalse(window.FindControl<DraggableResizeableControl>("SelectBox")!.IsHitTestVisible);
            window.MouseUp(end, MouseButton.Left);
            Assert.IsNull(selected);

            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            window.MouseUp(end, MouseButton.Left);
            Assert.AreEqual(new PluginCore.Rect(100, 100, 20, 10), selected?.RequestRect);
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public Task SelectedRegion_DragAndResize_KeepsPointerAlignedWithContent()
    {
        return RunSelectionTestAsync(window =>
        {
            window.MouseDown(new Point(100, 100), MouseButton.Left);
            window.MouseMove(new Point(300, 200), RawInputModifiers.LeftMouseButton);
            window.MouseUp(new Point(300, 200), MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            var selectBox = window.FindControl<DraggableResizeableControl>("SelectBox")!;

            window.MouseDown(new Point(150, 150), MouseButton.Left);
            window.MouseMove(new Point(170, 160), RawInputModifiers.LeftMouseButton);
            window.MouseMove(new Point(180, 170), RawInputModifiers.LeftMouseButton);
            window.MouseUp(new Point(180, 170), MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.AreEqual(new Rect(130, 120, 200, 100), selectBox.ContentRect);

            var thumb = selectBox.GetVisualDescendants().OfType<Thumb>().Single(control => control.Name == "ThumbTL");
            var thumbCenter = thumb.TranslatePoint(new Point(4, 4), window)!.Value;
            Assert.AreEqual(selectBox.ContentRect.Position, thumbCenter);
            window.MouseDown(thumbCenter, MouseButton.Left);
            window.MouseMove(thumbCenter + new Vector(20, 10), RawInputModifiers.LeftMouseButton);
            window.MouseMove(thumbCenter + new Vector(30, 20), RawInputModifiers.LeftMouseButton);
            window.MouseUp(thumbCenter + new Vector(30, 20), MouseButton.Left);
            Assert.AreEqual(new Rect(160, 140, 170, 80), selectBox.ContentRect);

            ScreenCaptureInfo? selected = null;
            window.SetToSelectMode(info => selected = info);
            window.GetVisualDescendants().OfType<Button>()
                .Single(button => button.GetVisualDescendants().OfType<FontIcon>().Any(icon => icon.Glyph == "\uf295"))
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.AreEqual(new PluginCore.Rect(160, 140, 170, 80), selected?.RequestRect);
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    [DataRow(1d)]
    [DataRow(1.25d)]
    [DataRow(1.5d)]
    [DataRow(2d)]
    public Task FinishCapture_ScaledDisplay_PreservesLeftEdgePixels(double scaling)
    {
        return RunSelectionTestAsync(async window =>
        {
            window.SetRenderScaling(scaling);
            window.Width = 800 / scaling;
            window.Height = 600 / scaling;
            Dispatcher.UIThread.RunJobs();
            var completion = new TaskCompletionSource<ScreenCaptureResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            window.SetToSelectBytesMode(result => completion.SetResult(result), () => completion.TrySetCanceled());
            var start = new Point(100 / scaling, 100 / scaling);
            var end = new Point(400 / scaling, 300 / scaling);
            window.MouseMove(start);
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            window.MouseUp(end, MouseButton.Left);

            var result = await completion.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using var output = result.Source;
            Assert.IsNotNull(output);
            Assert.AreEqual(300, output.Width);
            Assert.AreEqual(200, output.Height);
            foreach (var y in new[] { 0, 1, 99, 100, 101, 199 })
            foreach (var x in new[] { 0, 1, 20, 99, 100, 101, 150, 299 })
            {
                var pixel = output.At<Vec4b>(y, x);
                var expected = x < 100 ? new Vec4b(17, 83, 129, 255) : new Vec4b(211, 47, 31, 255);
                if (y >= 100)
                    expected = new Vec4b(11, 219, 71, 255);
                Assert.AreEqual(expected, pixel, $"Unexpected pixel at ({x},{y}), scaling={scaling}.");
            }
        });
    }

    [TestMethod]
    [DataRow(1d)]
    [DataRow(1.25d)]
    [DataRow(1.5d)]
    [DataRow(2d)]
    public Task FinishCapture_AfterLayout_PreservesPixelsAndAnnotations(double scaling)
    {
        return RunSelectionTestAsync(async window =>
        {
            window.SetRenderScaling(scaling);
            window.Width = 800 / scaling;
            window.Height = 600 / scaling;
            ConfigManger.Config.截图直接复制到剪贴板 = false;
            Dispatcher.UIThread.RunJobs();
            var start = new Point(100 / scaling, 100 / scaling);
            var end = new Point(462 / scaling, 376 / scaling);
            window.MouseMove(start);
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            window.MouseUp(end, MouseButton.Left);
            var annotation = new DraggableResizeableControl
            {
                ContentRect = new Rect(120 / scaling, 120 / scaling, 40 / scaling, 40 / scaling),
                IsSelected = true,
                Content = new Avalonia.Controls.Shapes.Rectangle { Fill = Avalonia.Media.Brushes.Red }
            };
            window.FindControl<Canvas>("Canvas")!.Children.Add(annotation);
            Dispatcher.UIThread.RunJobs();

            var completion = new TaskCompletionSource<ScreenCaptureResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            window.SetToSelectBytesMode(result => completion.SetResult(result), () => completion.TrySetCanceled());
            var saveButton = window.GetVisualDescendants().OfType<Button>()
                .Single(button => button.GetVisualDescendants().OfType<FontIcon>().Any(icon => icon.Glyph == "\uf295"));
            saveButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            var result = await completion.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using var output = result.Source;
            Assert.IsNotNull(output);
            Assert.AreEqual(362, output.Width);
            Assert.AreEqual(276, output.Height);
            foreach (var y in new[] { 0, 1, 99, 100, 101, 275 })
            foreach (var x in new[] { 0, 1, 99, 100, 101, 361 })
            {
                var expected = y >= 100 ? new Vec4b(11, 219, 71, 255)
                    : x < 100 ? new Vec4b(17, 83, 129, 255) : new Vec4b(211, 47, 31, 255);
                Assert.AreEqual(expected, output.At<Vec4b>(y, x),
                    $"Unexpected pixel at ({x},{y}), scaling={scaling}.");
            }
            Assert.AreEqual(new Vec4b(0, 0, 255, 255), output.At<Vec4b>(40, 40));
        });
    }

    [TestMethod]
    public Task EnterKey_SelectedRegionAndFocusedToolbarButton_DoesNotFinishCapture()
    {
        return RunSelectionTestAsync(async window =>
        {
            ConfigManger.Config.截图直接复制到剪贴板 = false;
            window.MouseDown(new Point(100, 100), MouseButton.Left);
            window.MouseMove(new Point(300, 200), RawInputModifiers.LeftMouseButton);
            window.MouseUp(new Point(300, 200), MouseButton.Left);
            Dispatcher.UIThread.RunJobs();

            var rectToolButton = window.GetVisualDescendants().OfType<Button>()
                .First(button => Equals(ToolTip.GetTip(button), Lang.Get("lang.kitopia.rectangle")));
            rectToolButton.Focus();
            Assert.IsTrue(rectToolButton.IsFocused);

            var completion = new TaskCompletionSource<ScreenCaptureResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            window.SetToSelectBytesMode(result => completion.SetResult(result), () => completion.TrySetCanceled());

            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(50);
            Dispatcher.UIThread.RunJobs();

            Assert.IsFalse(completion.Task.IsCompleted);
            Assert.IsTrue(window.IsVisible);
        });
    }

    [TestMethod]
    public Task EnterKey_WindowHoverSelection_CapturesHoveredWindow()
    {
        return RunSelectionTestAsync(window =>
        {
            ScreenCaptureInfo? selected = null;
            window.SetToSelectMode(info => selected = info);
            window.MouseMove(new Point(100, 100));
            Dispatcher.UIThread.RunJobs();

            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            Dispatcher.UIThread.RunJobs();

            Assert.IsTrue(selected.HasValue);
            Assert.AreEqual(ScreenCaptureType.窗口, selected.Value.ScreenCaptureType);
            Assert.AreEqual((nint)1, selected.Value.WindowInfo!.Value.Hwnd);
            Assert.AreEqual(new PluginCore.Rect(30, 40, 600, 500), selected.Value.RequestRect);
            Assert.IsFalse(window.IsVisible);
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public Task EnterKey_WithoutSelection_DoesNotCloseWindow()
    {
        return RunSelectionTestAsync(window =>
        {
            var completion = new TaskCompletionSource<ScreenCaptureResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            window.SetToSelectBytesMode(result => completion.SetResult(result), () => completion.TrySetCanceled());

            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            Dispatcher.UIThread.RunJobs();

            Assert.IsTrue(window.IsVisible);
            Assert.IsFalse(completion.Task.IsCompleted);
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public Task EnterKey_EditingTextAnnotation_InsertsNewlineWithoutFinishingCapture()
    {
        return RunSelectionTestAsync(window =>
        {
            ConfigManger.Config.截图直接复制到剪贴板 = false;
            window.MouseDown(new Point(100, 100), MouseButton.Left);
            window.MouseMove(new Point(300, 200), RawInputModifiers.LeftMouseButton);
            window.MouseUp(new Point(300, 200), MouseButton.Left);
            Dispatcher.UIThread.RunJobs();

            var textTool = new TextCaptureTool { Text = "abc", IsSelected = true };
            window.FindControl<Canvas>("Canvas")!.Children.Add(textTool);
            Dispatcher.UIThread.RunJobs();
            var editor = textTool.GetVisualDescendants().OfType<TextBox>().Single();
            editor.Focus();
            editor.CaretIndex = editor.Text!.Length;
            Assert.IsTrue(editor.IsFocused);

            var completion = new TaskCompletionSource<ScreenCaptureResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            window.SetToSelectBytesMode(result => completion.SetResult(result), () => completion.TrySetCanceled());

            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            Dispatcher.UIThread.RunJobs();

            Assert.IsTrue(window.IsVisible);
            Assert.IsFalse(completion.Task.IsCompleted);
            Assert.IsTrue(editor.Text.Contains('\n') || editor.Text.Contains('\r'));
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task RightClick_BeforeSelection_ClosesWindowAndCancels(bool hoverFirst)
    {
        return RunSelectionTestAsync(window =>
        {
            var cancelled = false;
            var completion = new TaskCompletionSource<ScreenCaptureResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            window.SetToSelectBytesMode(result => completion.SetResult(result), () =>
            {
                cancelled = true;
                completion.TrySetCanceled();
            });
            var point = new Point(120, 120);
            if (hoverFirst)
            {
                window.MouseMove(point);
                Dispatcher.UIThread.RunJobs();
            }

            window.MouseDown(point, MouseButton.Right);
            window.MouseUp(point, MouseButton.Right);
            Dispatcher.UIThread.RunJobs();

            Assert.IsTrue(cancelled);
            Assert.IsTrue(completion.Task.IsCanceled);
            Assert.IsFalse(window.IsVisible);
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task RightClick_AfterSelection_ResetsSelectionAndAllowsReselectOrExit(bool insideSelection)
    {
        return RunSelectionTestAsync(window =>
        {
            var closed = false;
            window.Closed += (_, _) => closed = true;
            ScreenCaptureInfo? selected = null;

            window.MouseDown(new Point(100, 100), MouseButton.Left);
            window.MouseMove(new Point(300, 200), RawInputModifiers.LeftMouseButton);
            window.MouseUp(new Point(300, 200), MouseButton.Left);
            Dispatcher.UIThread.RunJobs();

            var selectBox = window.FindControl<DraggableResizeableControl>("SelectBox")!;
            var toolBar = window.FindControl<Border>("ToolBar")!;
            var canvas = window.FindControl<Canvas>("Canvas")!;
            Assert.IsTrue(toolBar.IsVisible);
            Assert.IsTrue(selectBox.IsHitTestVisible);

            var rectButton = toolBar.GetVisualDescendants().OfType<Button>()
                .Single(button => Equals(ToolTip.GetTip(button), Lang.Get("lang.kitopia.rectangle")));
            rectButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.MouseDown(new Point(140, 130), MouseButton.Left);
            window.MouseMove(new Point(180, 170), RawInputModifiers.LeftMouseButton);
            window.MouseUp(new Point(180, 170), MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.HasCount(1, canvas.Children);
            Assert.HasCount(1, window.RedoStack);

            var rightClickPoint = insideSelection ? new Point(220, 150) : new Point(20, 20);
            window.MouseDown(rightClickPoint, MouseButton.Right);
            window.MouseUp(rightClickPoint, MouseButton.Right);
            Dispatcher.UIThread.RunJobs();

            Assert.IsFalse(closed);
            Assert.IsTrue(window.IsVisible);
            Assert.IsFalse(toolBar.IsVisible);
            Assert.IsFalse(selectBox.IsHitTestVisible);
            Assert.IsFalse(selectBox.ShowDragThumbs);
            Assert.IsEmpty(canvas.Children);
            Assert.IsEmpty(window.RedoStack);

            if (insideSelection)
            {
                window.SetToSelectMode(info => selected = info);
                window.MouseDown(new Point(50, 60), MouseButton.Left);
                window.MouseMove(new Point(150, 160), RawInputModifiers.LeftMouseButton);
                window.MouseUp(new Point(150, 160), MouseButton.Left);
                Dispatcher.UIThread.RunJobs();

                Assert.IsTrue(selected.HasValue);
                Assert.AreEqual(new PluginCore.Rect(50, 60, 100, 100), selected.Value.RequestRect);
            }
            else
            {
                window.MouseDown(rightClickPoint, MouseButton.Right);
                window.MouseUp(rightClickPoint, MouseButton.Right);
                Dispatcher.UIThread.RunJobs();

                Assert.IsTrue(closed);
                Assert.IsFalse(window.IsVisible);
            }
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public Task RightClick_DuringLeftDrag_AbortsDragAndSecondRightClickExits()
    {
        return RunSelectionTestAsync(window =>
        {
            var cancelled = false;
            window.SetToSelectBytesMode(_ => { }, () => cancelled = true);
            var selectBox = window.FindControl<DraggableResizeableControl>("SelectBox")!;
            var toolBar = window.FindControl<Border>("ToolBar")!;

            window.MouseDown(new Point(100, 100), MouseButton.Left);
            window.MouseMove(new Point(220, 180), RawInputModifiers.LeftMouseButton);
            Dispatcher.UIThread.RunJobs();

            window.MouseDown(new Point(220, 180), MouseButton.Right, RawInputModifiers.LeftMouseButton);
            window.MouseUp(new Point(220, 180), MouseButton.Right, RawInputModifiers.LeftMouseButton);
            window.MouseUp(new Point(220, 180), MouseButton.Left);
            Dispatcher.UIThread.RunJobs();

            Assert.IsFalse(cancelled);
            Assert.IsTrue(window.IsVisible);
            Assert.IsFalse(toolBar.IsVisible);
            Assert.IsFalse(selectBox.IsHitTestVisible);

            window.MouseDown(new Point(220, 180), MouseButton.Right);
            window.MouseUp(new Point(220, 180), MouseButton.Right);
            Dispatcher.UIThread.RunJobs();

            Assert.IsTrue(cancelled);
            Assert.IsFalse(window.IsVisible);
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public Task RightClick_OnToolBarOrTextEditor_DoesNotResetSelection()
    {
        return RunSelectionTestAsync(window =>
        {
            window.MouseDown(new Point(100, 100), MouseButton.Left);
            window.MouseMove(new Point(300, 200), RawInputModifiers.LeftMouseButton);
            window.MouseUp(new Point(300, 200), MouseButton.Left);
            Dispatcher.UIThread.RunJobs();

            var selectBox = window.FindControl<DraggableResizeableControl>("SelectBox")!;
            var toolBar = window.FindControl<Border>("ToolBar")!;
            var toolBarPoint = toolBar.TranslatePoint(new Point(toolBar.Bounds.Width / 2, toolBar.Bounds.Height / 2), window)!.Value;
            window.MouseDown(toolBarPoint, MouseButton.Right);
            window.MouseUp(toolBarPoint, MouseButton.Right);
            Dispatcher.UIThread.RunJobs();

            Assert.IsTrue(window.IsVisible);
            Assert.IsTrue(toolBar.IsVisible);
            Assert.IsTrue(selectBox.IsHitTestVisible);

            var textTool = new TextCaptureTool { Text = "abc", IsSelected = true };
            window.FindControl<Canvas>("Canvas")!.Children.Add(textTool);
            Dispatcher.UIThread.RunJobs();
            var editor = textTool.GetVisualDescendants().OfType<TextBox>().Single();
            var editorPoint = editor.TranslatePoint(new Point(editor.Bounds.Width / 2, editor.Bounds.Height / 2), window)!.Value;
            window.MouseDown(editorPoint, MouseButton.Right);
            window.MouseUp(editorPoint, MouseButton.Right);
            Dispatcher.UIThread.RunJobs();

            Assert.IsTrue(window.IsVisible);
            Assert.IsTrue(toolBar.IsVisible);
            Assert.IsTrue(selectBox.IsHitTestVisible);
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task LongCapture_WhileWaitingForConfirmation_CancelsAndRestoresToolBar(bool escape)
    {
        return RunSelectionTestAsync(window =>
        {
            window.MouseDown(new Point(100, 100), MouseButton.Left);
            window.MouseMove(new Point(300, 200), RawInputModifiers.LeftMouseButton);
            window.MouseUp(new Point(300, 200), MouseButton.Left);
            Dispatcher.UIThread.RunJobs();

            var selectBox = window.FindControl<DraggableResizeableControl>("SelectBox")!;
            var toolBar = window.FindControl<Border>("ToolBar")!;
            var longCaptureTooltip = window.FindControl<Border>("LongCaptureTooltip")!;
            var longCaptureButton = toolBar.GetVisualDescendants().OfType<Button>()
                .Single(button => Equals(ToolTip.GetTip(button), Lang.Get("lang.kitopia.scrolling_screenshot")));

            longCaptureButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();

            Assert.IsFalse(toolBar.IsVisible);
            Assert.IsTrue(longCaptureTooltip.IsVisible);
            window.MouseDown(new Point(50, 50), MouseButton.Left);
            window.MouseUp(new Point(50, 50), MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.IsTrue(longCaptureTooltip.IsVisible);

            if (escape) window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
            else
            {
                window.MouseDown(new Point(150, 150), MouseButton.Right);
                window.MouseUp(new Point(150, 150), MouseButton.Right);
            }
            Dispatcher.UIThread.RunJobs();

            Assert.IsTrue(window.IsVisible);
            Assert.IsFalse(longCaptureTooltip.IsVisible);
            Assert.IsTrue(toolBar.IsVisible);
            Assert.IsTrue(selectBox.IsHitTestVisible);

            // Subsequent right-clicks resume normal selection reset then exit.
            window.MouseDown(new Point(20, 20), MouseButton.Right);
            window.MouseUp(new Point(20, 20), MouseButton.Right);
            Dispatcher.UIThread.RunJobs();
            Assert.IsTrue(window.IsVisible);
            Assert.IsFalse(toolBar.IsVisible);
            Assert.IsFalse(selectBox.IsHitTestVisible);

            window.MouseDown(new Point(20, 20), MouseButton.Right);
            window.MouseUp(new Point(20, 20), MouseButton.Right);
            Dispatcher.UIThread.RunJobs();
            Assert.IsFalse(window.IsVisible);
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    [DataRow(true, false, false, false, false)]
    [DataRow(false, false, false, false, false)]
    [DataRow(false, true, true, false, false)]
    [DataRow(false, false, true, false, false)]
    [DataRow(false, false, false, true, false)]
    [DataRow(true, false, false, false, true)]
    public Task LongCapture_AutoScrolls_ThenFinishesOrHandsOffToManual(
        bool finish, bool cancelBeforeFirstFrame, bool useEscape, bool autoPause, bool scrollFailure)
    {
        return RunSelectionTestAsync(async window =>
        {
            const int width = 320;
            const int height = 360;
            const int scroll = 100;
            var timeout = TimeSpan.FromSeconds(5);
            using var document = new Mat(height + scroll * 2, width, MatType.CV_8UC4);
            Cv2.Randu(document, Scalar.All(0), Scalar.All(255));
            var offset = 0;
            var captures = 0;
            var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var opened = new TaskCompletionSource<LongScreenshotProgressWindow>(TaskCreationOptions.RunContinuationsAsynchronously);
            var restored = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var clipboard = new CaptureClipboard();
            var autoScrolled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var scrollSteps = 0;
            var capture = new TestCaptureManager
            {
                AutoScrollStep = () =>
                {
                    scrollSteps++;
                    if (autoPause && scrollSteps == 1) Volatile.Write(ref offset, scroll);
                    autoScrolled.TrySetResult();
                    if (scrollFailure) throw new ArgumentException("The automatic scroll step failed.");
                    return true;
                },
                ScrollingCapture = onFrame =>
                {
                    if (!cancelBeforeFirstFrame)
                    {
                        using var viewport = new Mat(document, new OpenCvSharp.Rect(0, Volatile.Read(ref offset), width, height));
                        onFrame(viewport);
                    }
                    if (Interlocked.Increment(ref captures) == 3) paused.TrySetResult();
                }
            };
            var previousServices = ServiceManager.Services;
            using var services = new ServiceCollection()
                .AddSingleton<IScreenCaptureManager>(capture)
                .AddSingleton<IClipboardService>(clipboard)
                .BuildServiceProvider();
            using var visibility = Visual.IsVisibleProperty.Changed.Subscribe(change =>
            {
                if (change.Sender is LongScreenshotProgressWindow { IsVisible: true } preview)
                    opened.TrySetResult(preview);
                if (change.Sender == window && window.IsVisible && opened.Task.IsCompleted)
                    restored.TrySetResult();
            });
            try
            {
                ServiceManager.Services = services;
                window.MouseDown(new Point(100, 100), MouseButton.Left);
                window.MouseMove(new Point(420, 460), RawInputModifiers.LeftMouseButton);
                window.MouseUp(new Point(420, 460), MouseButton.Left);
                Dispatcher.UIThread.RunJobs();

                var toolbar = window.FindControl<Border>("ToolBar")!;
                var longCapture = toolbar.GetVisualDescendants().OfType<Button>()
                    .Single(button => Equals(ToolTip.GetTip(button), Lang.Get("lang.kitopia.scrolling_screenshot")));
                longCapture.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                window.MouseDown(new Point(150, 150), MouseButton.Left);
                var progress = await opened.Task.WaitAsync(timeout);
                await paused.Task.WaitAsync(timeout);
                Assert.IsTrue(progress.IsVisible);
                Assert.IsFalse(clipboard.Image.Task.IsCompleted);

                var previewImage = progress.FindControl<Image>("PreviewImage")!;
                var finishButton = progress.FindControl<Button>("FinishButton")!;
                Assert.AreEqual(!cancelBeforeFirstFrame, finishButton.IsEnabled);
                if (autoPause)
                {
                    var header = progress.FindControl<TextBlock>("PreviewHeader")!;
                    var pausedHint = Lang.Get("lang.kitopia.scrolling_screenshot_auto_scroll_paused");
                    var autoPaused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    using var hintChanges = TextBlock.TextProperty.Changed.Subscribe(change =>
                    {
                        if (change.Sender == header && header.Text == pausedHint) autoPaused.TrySetResult();
                    });
                    if (header.Text != pausedHint) await autoPaused.Task.WaitAsync(timeout);
                    Assert.IsTrue(progress.IsVisible);
                    Assert.IsFalse(clipboard.Image.Task.IsCompleted);
                    Volatile.Write(ref offset, scroll * 2);
                    finishButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    using var result = await clipboard.Image.Task.WaitAsync(timeout);
                    Assert.AreEqual(document.Rows, result.Rows);
                    Assert.AreEqual(0, Cv2.Norm(document, result, NormTypes.L1));
                    Assert.IsFalse(progress.IsVisible);
                    Assert.IsFalse(window.IsVisible);
                    Assert.IsTrue(capture.ScrollingCaptureStopped);
                    Assert.IsNull(capture.PressEscape);
                    return;
                }

                if (!cancelBeforeFirstFrame)
                {
                    await autoScrolled.Task.WaitAsync(timeout);
                    if (!scrollFailure) capture.TakeOver!();
                    var header = progress.FindControl<TextBlock>("PreviewHeader")!;
                    var hint = Lang.Get("lang.kitopia.scrolling_screenshot_move_manually");
                    var switched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    using var hintChanges = TextBlock.TextProperty.Changed.Subscribe(change =>
                    {
                        if (change.Sender == header && header.Text == hint) switched.TrySetResult();
                    });
                    if (header.Text != hint) await switched.Task.WaitAsync(timeout);
                    await Task.Delay(550);
                    Assert.IsTrue(progress.IsVisible);
                    Assert.AreEqual(1, scrollSteps);

                    var previewUpdated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    using var previewChanges = Image.SourceProperty.Changed.Subscribe(change =>
                    {
                        if (change.Sender == previewImage && previewImage.Source is not null) previewUpdated.TrySetResult();
                    });
                    Volatile.Write(ref offset, scroll);
                    await previewUpdated.Task.WaitAsync(timeout);
                }

                if (finish)
                {
                    // Finish immediately after changing the viewport, before the next periodic sample.
                    Volatile.Write(ref offset, scroll * 2);
                    finishButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    using var result = await clipboard.Image.Task.WaitAsync(timeout);
                    Assert.AreEqual(document.Rows, result.Rows);
                    Assert.AreEqual(0, Cv2.Norm(document, result, NormTypes.L1));
                    Assert.IsFalse(window.IsVisible);
                }
                else
                {
                    if (useEscape) capture.PressEscape!();
                    else
                    {
                        progress.GetVisualDescendants().OfType<Button>()
                            .Single(button => Equals(button.Content, Lang.Get("lang.kitopia.cancel")))
                            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    }
                    await restored.Task.WaitAsync(timeout);
                    Assert.IsTrue(toolbar.IsVisible);
                    Assert.IsFalse(clipboard.Image.Task.IsCompleted);
                }

                Assert.IsFalse(progress.IsVisible);
                Assert.AreEqual(1, capture.ScrollingCaptureStarts);
                Assert.AreEqual(cancelBeforeFirstFrame ? 0 : 1, scrollSteps);
                Assert.IsTrue(capture.ScrollingCaptureStopped);
                Assert.IsNull(capture.PressEscape);
            }
            finally
            {
                window.Close();
                ServiceManager.Services = previousServices;
            }
        });
    }

    [TestMethod]
    public Task SelectBytes_InvalidCrop_ClosesWindowAndCancels()
    {
        return RunSelectionTestAsync(window =>
        {
            var completion = new TaskCompletionSource<ScreenCaptureResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            window.SetToSelectBytesMode(result => completion.SetResult(result), () => completion.TrySetCanceled());
            window.FindControl<DraggableResizeableControl>("SelectBox")!.ContentRect = new Rect(900, 700, 20, 20);
            var copyButton = window.FindControl<Border>("ToolBar")!.GetVisualDescendants().OfType<Button>()
                .Single(button => Equals(ToolTip.GetTip(button), Lang.Get("lang.kitopia.copy_to_clipboard")));

            copyButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            Assert.IsTrue(completion.Task.IsCanceled);
            Assert.IsFalse(window.IsVisible);
            return Task.CompletedTask;
        });
    }

#if WINDOWS
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public Task RecordingController_StopOrExternalClose_SignalsOwnerExactlyOnce(bool clickStop)
    {
        return RunSelectionTestAsync(_ =>
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var stops = 0;
            var controller = new ScreenRecordingControllerWindow(new ScreenCaptureInfo
            {
                ScreenInfo = new PluginCore.Rect(0, 0, 800, 600),
                RequestRect = new PluginCore.Rect(10, 10, 320, 200)
            }, clock, () => stops++, new Kitopia.Desktop.Platform.Windows.ScreenCapture.ScreenRecordingService());
            try
            {
                controller.Show();
                if (clickStop)
                {
                    var button = controller.FindControl<Button>("StopButton")!;
                    button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.AreEqual(1, stops);
                    Assert.IsFalse(button.IsEnabled);
                    Assert.IsTrue(controller.IsVisible);
                }
            }
            finally { controller.Close(); }
            Assert.AreEqual(1, stops);
            Assert.IsFalse(clock.IsRunning);
            return Task.CompletedTask;
        });
    }
#endif

    [TestMethod]
    [DataRow(1d, false)]
    [DataRow(1.5d, false)]
    [DataRow(1d, true)]
    [DataRow(1.5d, true)]
    public Task FinishCapture_MosaicBlursOnlyPaintedPixelsAcrossColorBoundary(double scaling, bool alongTopEdge)
    {
        return RunSelectionTestAsync(async window =>
        {
            window.SetRenderScaling(scaling);
            window.Width = 800 / scaling;
            window.Height = 600 / scaling;
            Dispatcher.UIThread.RunJobs();
            var start = new Point(100 / scaling, alongTopEdge ? 0 : 100 / scaling);
            var end = new Point(400 / scaling, 300 / scaling);
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            window.MouseUp(end, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            var toolbar = window.FindControl<Border>("ToolBar")!;
            toolbar.GetVisualDescendants().OfType<Button>()
                .Single(button => Equals(ToolTip.GetTip(button), Lang.Get("lang.kitopia.mosaic")))
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var strokeY = (alongTopEdge ? 40 : 150) / scaling;
            window.MouseDown(new Point(155 / scaling, strokeY), MouseButton.Left);
            if (alongTopEdge)
            {
                window.MouseMove(new Point(155 / scaling, 0), RawInputModifiers.LeftMouseButton);
                window.MouseMove(new Point(245 / scaling, 0), RawInputModifiers.LeftMouseButton);
            }
            var strokeEnd = new Point(245 / scaling, strokeY);
            window.MouseMove(strokeEnd, RawInputModifiers.LeftMouseButton);
            window.MouseUp(strokeEnd, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();

            var completion = new TaskCompletionSource<ScreenCaptureResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            window.SetToSelectBytesMode(result => completion.SetResult(result), () => completion.TrySetCanceled());
            toolbar.GetVisualDescendants().OfType<Button>()
                .Single(button => button.GetVisualDescendants().OfType<FontIcon>().Any(icon => icon.Glyph == "\uf295"))
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            using var output = (await completion.Task.WaitAsync(TimeSpan.FromSeconds(5))).Source;
            Assert.IsNotNull(output);
            var blended = output.At<Vec4b>(alongTopEdge ? 0 : 50, 100);
            Assert.IsTrue(blended.Item0 is > 40 and < 180, $"Mosaic did not blend the edge: {blended}");
            Assert.AreEqual((byte)255, blended.Item3);
            Assert.AreEqual(new Vec4b(17, 83, 129, 255), output.At<Vec4b>(20, 99));
            Assert.AreEqual(new Vec4b(211, 47, 31, 255), output.At<Vec4b>(20, 100));
        });
    }

    [TestMethod]
    public Task SelectionShade_DimsOutsideAndClearsPreviousSelection()
    {
        return RunSelectionTestAsync(window =>
        {
            var shade = window.FindControl<SelectionShade>("Shade")!;
            using var surface = new Avalonia.Media.Imaging.RenderTargetBitmap(new PixelSize(800, 600));
            using var pixels = new Mat(600, 800, MatType.CV_8UC4);
            void Draw()
            {
                Dispatcher.UIThread.RunJobs();
                surface.Render(shade);
                surface.CopyPixels(new PixelRect(surface.PixelSize), pixels.Data, 800 * 600 * 4, 800 * 4);
            }

            window.MouseDown(new Point(100, 100), MouseButton.Left);
            window.MouseMove(new Point(300, 200), RawInputModifiers.LeftMouseButton);
            Draw();
            Assert.AreEqual((byte)0, pixels.At<Vec4b>(150, 200).Item3);
            foreach (var (x, y) in new[] { (80, 150), (310, 150), (200, 90), (200, 210), (80, 90) })
                Assert.IsTrue(pixels.At<Vec4b>(y, x).Item3 is 127 or 128);
            window.MouseMove(new Point(150, 200), RawInputModifiers.LeftMouseButton);
            Draw();
            Assert.IsTrue(pixels.At<Vec4b>(150, 200).Item3 is 127 or 128);
            Assert.AreEqual((byte)0, pixels.At<Vec4b>(150, 120).Item3);
            window.MouseUp(new Point(150, 200), MouseButton.Left);
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public Task Mosaic_UndoLastStroke_ReleasesImagesAndAllowsRedrawing()
    {
        return RunSelectionTestAsync(window =>
        {
            window.MouseDown(new Point(100, 100), MouseButton.Left);
            window.MouseMove(new Point(300, 200), RawInputModifiers.LeftMouseButton);
            window.MouseUp(new Point(300, 200), MouseButton.Left);
            Dispatcher.UIThread.RunJobs();

            var toolbar = window.FindControl<Border>("ToolBar")!;
            var mosaic = toolbar.GetVisualDescendants().OfType<Button>()
                .Single(button => Equals(ToolTip.GetTip(button), Lang.Get("lang.kitopia.mosaic")));
            var undo = toolbar.GetVisualDescendants().OfType<Button>()
                .Single(button => Equals(ToolTip.GetTip(button), Lang.Get("lang.kitopia.undo")));
            var image = window.FindControl<Image>("MosaicImage")!;
            var points = window.FindControl<PenCaptureTool>("MosaicCanvas")!.Points;
            mosaic.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var start = new Point(140, 130);
            var end = new Point(180, 170);
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            window.MouseUp(end, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            var source = image.Source;
            var mask = image.Clip;
            Assert.IsNotNull(source);
            Assert.IsNotNull(mask);
            Assert.IsTrue(mask.FillContains(new Point(160, 150)));
            Assert.IsFalse(mask.FillContains(new Point(210, 161)));
            var firstStroke = points.ToArray();
            Assert.AreEqual(new Point(-1, -1), firstStroke[^1]);

            // A shared coordinate must not cause undo to remove a point from the first stroke.
            window.MouseDown(end, MouseButton.Left);
            window.MouseMove(new Point(230, 155), RawInputModifiers.LeftMouseButton);
            window.MouseUp(new Point(230, 155), MouseButton.Left);
            Assert.HasCount(2, window.RedoStack);
            Assert.IsTrue(image.Clip!.FillContains(new Point(210, 161)));
            undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            CollectionAssert.AreEqual(firstStroke, points.ToArray());
            Assert.AreSame(source, image.Source);
            Assert.IsTrue(image.Clip!.FillContains(new Point(160, 150)));
            Assert.IsFalse(image.Clip.FillContains(new Point(210, 161)));

            undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.IsEmpty(points);
            Assert.IsNull(image.Source);
            Assert.IsNull(image.Clip);

            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            Dispatcher.UIThread.RunJobs();
            Assert.IsNotNull(image.Source);
            Assert.IsNotNull(image.Clip);
            Assert.AreNotSame(source, image.Source);
            Assert.AreNotSame(mask, image.Clip);
            undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.MouseUp(end, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.IsEmpty(window.RedoStack);
            Assert.IsEmpty(points);
            Assert.IsNull(image.Source);
            Assert.IsNull(image.Clip);
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public Task Preview_SamplesCornersAndExportsSelectedPixels()
    {
        return RunSelectionTestAsync(async _ =>
        {
            var manager = new TestCaptureManager
            {
                PreviewScreens = [new ScreenCaptureInfo { ScreenInfo = new PluginCore.Rect(0, 0, 800, 600) }]
            };
            var window = new ScreenCaptureWindow(manager.PreviewScreens, manager);
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var display = window.FindControl<Image>("Image")!;
                Assert.IsInstanceOfType<Avalonia.Media.Imaging.WriteableBitmap>(display.Source);
                foreach (var corner in new[] { new Point(0, 0), new Point(799, 599) })
                {
                    window.MouseMove(corner);
                    Assert.AreEqual("#C04039", window.FindControl<TextBlock>("ColorHex")!.Text);
                    var magnifier = (Avalonia.Media.Imaging.WriteableBitmap)window.FindControl<Image>("MagnifierImage")!.Source!;
                    using var frame = magnifier.Lock();
                    using var pixels = Mat.WrapPixelData(11, 11, MatType.CV_8UC4, frame.Address, frame.RowBytes);
                    Assert.AreEqual(new Vec4b(57, 64, 192, 255), pixels.At<Vec4b>(5, 5));
                    var outside = corner.X == 0 ? 0 : 10;
                    Assert.AreEqual(new Vec4b(0, 0, 0, 255), pixels.At<Vec4b>(outside, outside));
                }
                var completion = new TaskCompletionSource<ScreenCaptureResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                window.SetToSelectBytesMode(result => completion.SetResult(result), () => completion.TrySetCanceled());
                window.MouseDown(new Point(100, 100), MouseButton.Left);
                window.MouseMove(new Point(300, 200), RawInputModifiers.LeftMouseButton);
                window.MouseUp(new Point(300, 200), MouseButton.Left);
                using var output = (await completion.Task.WaitAsync(TimeSpan.FromSeconds(5))).Source;
                Assert.IsNotNull(output);
                Assert.AreEqual(new Vec4b(57, 64, 192, 255), output.At<Vec4b>(99, 199));
                Assert.IsNull(display.Source);
            }
            finally { window.Close(); }
        });
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task SelectionWindow_OffsetScreens_CopiesStridedPixelsAndClearsGapsOnEscape(bool direct)
    {
        return RunSelectionTestAsync(_ =>
        {
            using var parent = new Mat(80, 200, MatType.CV_8UC4, new Scalar(9, 25, 128, 255));
            using var left = parent[new OpenCvSharp.Rect(8, 0, 120, 80)];
            using var right = new Mat(80, 120, MatType.CV_8UC4, new Scalar(57, 64, 192, 255));
            var manager = new TestCaptureManager
            {
                PreviewScreens = [
                    new ScreenCaptureInfo { ScreenInfo = new PluginCore.Rect(-120, 0, 120, 80) },
                    new ScreenCaptureInfo { ScreenInfo = new PluginCore.Rect(0, 20, 120, 80) }
                ]
            };
            ScreenCaptureWindow? window = null;
            using var subscription = Visual.IsVisibleProperty.Changed.Subscribe(change =>
            {
                if (change.Sender is ScreenCaptureWindow picker && picker.IsVisible) window = picker;
            });
            try
            {
                if (direct)
                {
                    new Kitopia.Desktop.Services.ScreenCaptureWindow(manager).CaptureScreen();
                    Assert.IsNotNull(window);
                }
                else
                {
                    window = new ScreenCaptureWindow([
                        new ScreenCaptureResult { Source = left, Info = manager.PreviewScreens[0] },
                        new ScreenCaptureResult { Source = right, Info = manager.PreviewScreens[1] }
                    ]);
                    window.Show();
                }
                parent.SetTo(Scalar.All(0));
                right.SetTo(Scalar.All(0));
                var display = window.FindControl<Image>("Image")!;
                var bitmap = (Avalonia.Media.Imaging.WriteableBitmap)display.Source!;
                Assert.AreEqual(new PixelSize(240, 100), bitmap.PixelSize);
                using (var buffer = bitmap.Lock())
                using (var pixels = Mat.WrapPixelData(100, 240, MatType.CV_8UC4, buffer.Address, buffer.RowBytes))
                {
                    Assert.AreEqual(new Vec4b(9, 25, 128, 255), pixels.At<Vec4b>(79, 119));
                    Assert.AreEqual(new Vec4b(57, 64, 192, 255), pixels.At<Vec4b>(20, 120));
                    Assert.AreEqual(default(Vec4b), pixels.At<Vec4b>(19, 120));
                    Assert.AreEqual(default(Vec4b), pixels.At<Vec4b>(80, 119));
                }

                window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
                Assert.IsFalse(window.IsVisible);
                Assert.IsNull(display.Source);
                Assert.IsFalse(left.IsDisposed);
                Assert.IsFalse(right.IsDisposed);
            }
            finally { window?.Close(); }
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public Task LongScreenshotPreview_ResizesStridedInputAndOwnsEachDisplayBitmap()
    {
        return RunSelectionTestAsync(_ =>
        {
            var progress = new LongScreenshotProgressWindow();
            var preview = progress.FindControl<Image>("PreviewImage")!;
            try
            {
                progress.Show();
                using var parent = new Mat(440, 104, MatType.CV_8UC4, Scalar.All(0));
                using var image = parent.SubMat(new OpenCvSharp.Rect(2, 0, 100, 440));
                image.SetTo(new Scalar(12, 34, 56, 255));
                progress.UpdateImage(image);
                var first = (Avalonia.Media.Imaging.WriteableBitmap)preview.Source!;
                image.SetTo(Scalar.All(0));
                Assert.AreEqual(new PixelSize(50, 220), first.PixelSize);
                using (var buffer = first.Lock())
                using (var pixels = Mat.WrapPixelData(220, 50, MatType.CV_8UC4, buffer.Address, buffer.RowBytes))
                    Assert.AreEqual(new Vec4b(12, 34, 56, 255), pixels.At<Vec4b>(219, 49));
                progress.UpdateImage(image);
                Assert.AreNotSame(first, preview.Source);
                Assert.Throws<ObjectDisposedException>(() => { using var frame = first.Lock(); });
            }
            finally { progress.Close(); }
            Assert.IsNull(preview.Source);
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public Task SelectionWindow_Close_DetachesOwnedDisplayImages()
    {
        return RunSelectionTestAsync(window =>
        {
            var display = window.FindControl<Image>("Image")!;
            var magnifier = window.FindControl<Image>("MagnifierImage")!;
            Assert.IsNotNull(display.Source);
            Assert.IsNotNull(magnifier.Source);
            window.Close();
            Assert.IsNull(display.Source);
            Assert.IsNull(magnifier.Source);
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public async Task RequestUserSelectScreenBytesAsync_Cancelled_ClosesPickerWindow()
    {
        await HeadlessTest.RunAsync(async () =>
        {
            var previousServices = ServiceManager.Services;
            ConfigManger.Configs.TryGetValue("KitopiaConfig", out var previousConfig);
            using var services = new ServiceCollection().AddSingleton<IScreenCaptureManager, TestCaptureManager>()
                .BuildServiceProvider();
            using var cancellation = new CancellationTokenSource();
            ScreenCaptureWindow? window = null;
            using var subscription = Visual.IsVisibleProperty.Changed.Subscribe(change =>
            {
                if (change.Sender is ScreenCaptureWindow picker) window = picker;
            });
            try
            {
                ServiceManager.Services = services;
                ConfigManger.Configs["KitopiaConfig"] = new KitopiaConfig();
                var capture = new Kitopia.Desktop.Services.ScreenCaptureWindow()
                    .RequestUserSelectScreenBytesAsync(cancellation.Token);
                Dispatcher.UIThread.RunJobs();
                Assert.IsNotNull(window);
                Assert.IsTrue(window.IsVisible);

                cancellation.Cancel();
                Dispatcher.UIThread.RunJobs();

                await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => capture.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.IsFalse(window.IsVisible);
            }
            finally
            {
                try { window?.Close(); }
                finally
                {
                    ServiceManager.Services = previousServices;
                    if (previousConfig is null) ConfigManger.Configs.Remove("KitopiaConfig");
                    else ConfigManger.Configs["KitopiaConfig"] = previousConfig;
                    if (window is not null) WeakReferenceMessenger.Default.UnregisterAll(window);
                }
            }
            return true;
        });
    }

    [TestMethod]
    public async Task SelectionWindow_ClosedHandlerThrows_RestoresOriginalConfigEntry()
    {
        var configs = ConfigManger.Configs;
        var original = new KitopiaConfig();
        var failure = new InvalidOperationException("deliberate selection window cleanup failure");
        try
        {
            ConfigManger.Configs = new() { ["KitopiaConfig"] = original };
            var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => RunSelectionTestAsync(window =>
            {
                Assert.AreNotSame(original, ConfigManger.Config);
                window.Closed += (_, _) => throw failure;
                return Task.CompletedTask;
            }));
            Assert.AreSame(failure, error);
            Assert.AreSame(original, ConfigManger.Config);
        }
        finally
        {
            ConfigManger.Configs = configs;
        }
    }

    [STATestMethod]
    [TestCategory("WindowsIntegration")]
    public void NativeSelector_RendersPreviewAndShade_WithoutReplacingOtherWindowsCompositor()
    {
        if (Environment.GetEnvironmentVariable("KITOPIA_RUN_SELECTOR_WINDOW_TEST") != "1")
            Assert.Inconclusive("Run this test alone on a GPU-enabled Windows desktop with KITOPIA_RUN_SELECTOR_WINDOW_TEST=1.");

        var previousServices = ServiceManager.Services;
        var previousConfigs = ConfigManger.Configs;
        var manager = new TestCaptureManager();
        using var services = new ServiceCollection().AddSingleton<IScreenCaptureManager>(manager).BuildServiceProvider();
        try
        {
            ConfigManger.Configs = new() { ["KitopiaConfig"] = new KitopiaConfig() };
            Kitopia.Desktop.Program.BuildAvaloniaApp().SetupWithoutStarting();
            ServiceManager.Services = services;
            var normal = new Window();
            try
            {
                var shared = ElementComposition.GetElementVisual(normal)!.Compositor;
                var bounds = normal.Screens.Primary!.Bounds;
                var screen = new ScreenCaptureInfo { ScreenInfo = new PluginCore.Rect(bounds.X, bounds.Y, bounds.Width, bounds.Height) };
                var selector = new ScreenCaptureWindow([screen], manager);
                var hwnd = new HWND(selector.TryGetPlatformHandle()!.Handle);
                try
                {
                    selector.Show();
                    Assert.AreNotSame(shared, ElementComposition.GetElementVisual(selector)!.Compositor);
                    // Keep real pointer movement from auto-selecting a window during the pixel checks.
                    WeakReferenceMessenger.Default.Send<string, string>("Selected", "ScreenCapture");
                    var shade = selector.FindControl<SelectionShade>("Shade")!;
                    shade.Selection = new Rect(selector.ClientSize);
                    // Read the actual HWND, not a RenderTargetBitmap of the control tree. A window
                    // created with NOREDIRECTIONBITMAP can render offscreen but show no pixels.
                    uint original = bounds.X < 0 ? 0x091980u : 0x3940c0u;
                    ExpectColor(original);
                    shade.Selection = default;
                    // A 50% opacity blend can round each 8-bit channel up or down by one.
                    ExpectColor((original & 0xfefefe) >> 1, tolerance: 1);
                    selector.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
                    Assert.IsFalse(User32.IsWindow(hwnd));
                    Assert.IsNull(selector.FindControl<Image>("Image")!.Source);

                    void ExpectColor(uint expected, int tolerance = 0)
                    {
                        bool Matches(uint value) => value != uint.MaxValue &&
                            Math.Abs((byte)value - (byte)expected) <= tolerance &&
                            Math.Abs((byte)(value >> 8) - (byte)(expected >> 8)) <= tolerance &&
                            Math.Abs((byte)(value >> 16) - (byte)(expected >> 16)) <= tolerance;

                        var frame = new DispatcherFrame();
                        var watch = System.Diagnostics.Stopwatch.StartNew();
                        uint pixel = 0;
                        using var timer = DispatcherTimer.Run(() =>
                        {
                            using var dc = User32.GetDC(hwnd);
                            pixel = (uint)Gdi32.GetPixel(dc, bounds.Width / 2, bounds.Height / 2);
                            if (!Matches(pixel) && watch.Elapsed < TimeSpan.FromSeconds(5)) return true;
                            frame.Continue = false;
                            return false;
                        }, TimeSpan.FromMilliseconds(20));
                        Dispatcher.UIThread.PushFrame(frame);
                        Assert.IsTrue(Matches(pixel), $"Expected COLORREF {expected:x6}, got {pixel:x8}.");
                    }
                }
                finally { if (selector.IsVisible) selector.Close(); }

                var next = new Window();
                try { Assert.AreSame(shared, ElementComposition.GetElementVisual(next)!.Compositor); }
                finally { next.Close(); }
            }
            finally { normal.Close(); }
        }
        finally
        {
            ServiceManager.Services = previousServices;
            ConfigManger.Configs = previousConfigs;
        }
    }

    private static async Task RunSelectionTestAsync(Func<ScreenCaptureWindow, Task> test)
    {
        await HeadlessTest.RunAsync(async () =>
        {
            var previousServices = ServiceManager.Services;
            ConfigManger.Configs.TryGetValue("KitopiaConfig", out var previousConfig);
            using var services = new ServiceCollection()
                .AddSingleton<IScreenCaptureManager, TestCaptureManager>()
                .BuildServiceProvider();
            using var image = new Mat(600, 800, MatType.CV_8UC4, new Scalar(17, 83, 129, 255));
            using (var rightBand = image[new OpenCvSharp.Rect(200, 0, 600, 600)])
                rightBand.SetTo(new Scalar(211, 47, 31, 255));
            using (var bottomBand = image[new OpenCvSharp.Rect(0, 200, 800, 400)])
                bottomBand.SetTo(new Scalar(11, 219, 71, 255));
            ScreenCaptureWindow? window = null;
            try
            {
                ServiceManager.Services = services;
                ConfigManger.Configs["KitopiaConfig"] = new KitopiaConfig();
                window = new ScreenCaptureWindow(new[]
                {
                    new ScreenCaptureResult
                    {
                        Source = image,
                        Info = new ScreenCaptureInfo { ScreenInfo = new PluginCore.Rect(0, 0, 800, 600) }
                    }
                });
                window.Show();
                Dispatcher.UIThread.RunJobs();
                await test(window);
            }
            finally
            {
                try { window?.Close(); }
                finally
                {
                    ServiceManager.Services = previousServices;
                    if (previousConfig is null) ConfigManger.Configs.Remove("KitopiaConfig");
                    else ConfigManger.Configs["KitopiaConfig"] = previousConfig;
                    if (window is not null) WeakReferenceMessenger.Default.UnregisterAll(window);
                }
            }
            return true;
        });
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task CaptureAction_AsyncCompletionOrFailure_ReleasesImageAfterExecution(bool fail)
    {
        return RunSelectionTestAsync(async _ =>
        {
            var previousServices = ServiceManager.Services;
            using var services = new ServiceCollection().AddSingleton<IActionRegistry, ActionRegistry>().BuildServiceProvider();
            ServiceManager.Services = services;
            using var image = new Mat(1, 1, MatType.CV_8UC4, Scalar.All(255));
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ActionContext? received = null;
            var imageAliveOnUiThread = false;
            var action = new TestCaptureAction
            {
                Run = async context =>
                {
                    received = context;
                    await completion.Task;
                    await Dispatcher.UIThread.InvokeAsync(() => imageAliveOnUiThread = !image.IsDisposed);
                    if (fail) throw new InvalidOperationException("capture action failed");
                }
            };
            using var registration = services.GetRequiredService<IActionRegistry>().Register(action);
            try
            {
                var execution = (Task)typeof(ScreenCaptureWindow).GetMethod("ExecuteCaptureActionAsync",
                    BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null,
                    [action, new ScreenCaptureResult { Source = image }])!;
                Assert.IsFalse(execution.IsCompleted);
                Assert.IsFalse(image.IsDisposed);
                completion.SetResult();
                await execution;
                Assert.IsTrue(image.IsDisposed);
                Assert.IsTrue(imageAliveOnUiThread);
                Assert.IsNotNull(received);
                Assert.AreSame(image, received.GetValue<Mat>("image"));
                Assert.AreSame(image, received.GetValue<ScreenCaptureResult>("capture").Source);
                Assert.AreEqual(1, action.Executions);
            }
            finally { ServiceManager.Services = previousServices; }
        });
    }

    private sealed class TestCaptureAction : IAction
    {
        public ActionDefinition Definition { get; } = new()
        {
            Id = "test/capture", Name = "Custom action", Description = "Custom plugin action",
            Category = "Tests", Order = 0, IconSymbol = 1, Surfaces = ActionSurface.ScreenCapture,
            Inputs = [new("image", ActionInputType.Image, Required: true), new("capture", ActionInputType.ScreenCapture, Required: true)]
        };
        public Func<ActionContext, Task>? Run { get; init; }
        public int Executions { get; private set; }
        public ValueTask ExecuteAsync(ActionContext context, CancellationToken cancellationToken = default)
        {
            Executions++;
            return new ValueTask(Run?.Invoke(context) ?? Task.CompletedTask);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task CaptureScreen_PreviewCopyFails_ReleasesWindowAndBitmap(bool secondScreen)
    {
        return RunSelectionTestAsync(_ =>
        {
            Avalonia.Media.Imaging.WriteableBitmap? display = null;
            ScreenCaptureWindow? created = null;
            using var windows = Avalonia.Controls.Window.TitleProperty.Changed.Subscribe(change =>
            {
                if (change.Sender is ScreenCaptureWindow picker) created = picker;
            });
            var failure = new InvalidOperationException("The display was disconnected.");
            var screens = new List<ScreenCaptureInfo> { new() { ScreenInfo = new PluginCore.Rect(0, 0, 120, 80) } };
            if (secondScreen) screens.Insert(0, new ScreenCaptureInfo { ScreenInfo = new PluginCore.Rect(-120, 0, 120, 80) });
            var capture = new Kitopia.Desktop.Services.ScreenCaptureWindow(new TestCaptureManager
            {
                PreviewScreens = screens,
                BeforePreview = screen =>
                {
                    if (screen.ScreenInfo!.Value.X < 0) return;
                    display = created!.FindControl<Image>("Image")!.Source as Avalonia.Media.Imaging.WriteableBitmap;
                    throw failure;
                }
            });
            try
            {
                Assert.AreSame(failure, Assert.ThrowsExactly<InvalidOperationException>(capture.CaptureScreen));
                Assert.IsNotNull(created);
                Assert.IsNull(created.FindControl<Image>("Image")!.Source);
                Assert.IsNull(created.PlatformImpl);
                Assert.IsNotNull(display);
                Assert.Throws<ObjectDisposedException>(() => { using var frame = display.Lock(); });
            }
            finally { created?.Close(); }
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public Task CaptureScreen_WindowConstructionFails_DisposesCapturedImage()
    {
        return RunSelectionTestAsync(_ =>
        {
            var previousServices = ServiceManager.Services;
            var failure = new InvalidOperationException("Window enumeration failed.");
            using var image = new Mat(1, 1, MatType.CV_8UC4);
            using var services = new ServiceCollection()
                .AddSingleton<IScreenCaptureManager>(new TestCaptureManager
                {
                    CapturedImage = image,
                    WindowInfoFailure = failure
                })
                .BuildServiceProvider();
            ServiceManager.Services = services;
            try
            {
                var capture = new Kitopia.Desktop.Services.ScreenCaptureWindow();
                Assert.AreSame(failure, Assert.ThrowsExactly<InvalidOperationException>(capture.CaptureScreen));
                Assert.IsTrue(image.IsDisposed);
            }
            finally
            {
                ServiceManager.Services = previousServices;
            }
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public Task DirectCopy_ReportsOnlyTheClipboardOutcome(bool succeeds)
    {
        return RunSelectionTestAsync(async window =>
        {
            ConfigManger.Config.截图直接复制到剪贴板 = true;
            var clipboard = new CaptureClipboard(succeeds);
            var notifications = new RecordingNotificationService();
            var previous = ServiceManager.Services;
            using var services = new ServiceCollection().AddSingleton<IClipboardService>(clipboard)
                .AddSingleton<INotificationService>(notifications).BuildServiceProvider();
            try
            {
                ServiceManager.Services = services;
                window.MouseDown(new Point(100, 100), MouseButton.Left);
                window.MouseMove(new Point(220, 180), RawInputModifiers.LeftMouseButton);
                window.MouseUp(new Point(220, 180), MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                using var image = await clipboard.Image.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.HasCount(1, notifications.Messages);
                Assert.AreEqual(succeeds ? NotificationSeverity.Success : NotificationSeverity.Error,
                    notifications.Messages[0].Severity);
            }
            finally { ServiceManager.Services = previous; }
        });
    }

    private sealed class CaptureClipboard(bool succeeds = true) : IClipboardService
    {
        public TaskCompletionSource<Mat> Image { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<bool> SetImageAsync(ScreenCaptureResult result)
        {
            var source = result.Source;
            Assert.IsNotNull(source, "Capture must provide an image to the clipboard.");
            Image.SetResult(source.Clone());
            return Task.FromResult(succeeds);
        }

        public bool HasText() => throw new NotSupportedException();
        public string? GetText() => throw new NotSupportedException();
        public bool SetText(string text) => throw new NotSupportedException();
        public bool HasFiles() => throw new NotSupportedException();
        public IReadOnlyList<string> GetFiles() => throw new NotSupportedException();
        public bool HasImage() => throw new NotSupportedException();
        public Mat? GetImage() => throw new NotSupportedException();
    }

    private sealed class TestCaptureManager : IScreenCaptureManager, IScrollingScreenCapture, IScreenCapturePreview
    {
        public List<ScreenCaptureInfo>? PreviewScreens { get; init; }
        public List<ScreenCaptureInfo>? GetPreviewScreens() => PreviewScreens;
        public Action<ScreenCaptureInfo>? BeforePreview { get; init; }
        public void CopyPreview(ScreenCaptureInfo screen, Span<byte> destination, int rowBytes)
        {
            BeforePreview?.Invoke(screen);
            var bounds = screen.ScreenInfo!.Value;
            ReadOnlySpan<byte> pixel = bounds.X < 0 ? [9, 25, 128, 255] : [57, 64, 192, 255];
            for (var y = 0; y < bounds.Height; y++)
                for (var x = 0; x < bounds.Width; x++)
                    pixel.CopyTo(destination[(y * rowBytes + x * 4)..]);
        }

        public Action<Action<Mat>>? ScrollingCapture { get; init; }
        public Func<bool>? AutoScrollStep { get; init; }
        public Action? TakeOver { get; private set; }
        public Action? PressEscape { get; private set; }
        public int ScrollingCaptureStarts { get; private set; }
        public bool ScrollingCaptureStopped { get; private set; }
        public Mat? CapturedImage { get; init; }
        public Exception? WindowInfoFailure { get; init; }

        public List<WindowInfo> GetAllWindowInfo() => WindowInfoFailure is { } failure ? throw failure :
        [
            new WindowInfo { Hwnd = (IntPtr)2, Rect = new PluginCore.Rect(60, 60, 200, 200), ZIndex = 3 },
            new WindowInfo { Hwnd = (IntPtr)1, Rect = new PluginCore.Rect(30, 40, 600, 500), ZIndex = 0 },
            new WindowInfo { Hwnd = (IntPtr)3, Rect = new PluginCore.Rect(70, 70, 150, 150), ZIndex = 0 }
        ];

        public void SetCaptureMethodName(string methodName) => throw new NotSupportedException();
        public List<string> GetCaptureMethodName() => throw new NotSupportedException();
        public List<ScreenCaptureInfo> GetAllScreenInfo() => throw new NotSupportedException();
        public ScreenCaptureInfo GetScreenCaptureInfoByIndex(int index) => throw new NotSupportedException();
        public Stack<ScreenCaptureResult> CaptureAllScreenBytes() => new([
            new ScreenCaptureResult
            {
                Source = CapturedImage ?? new Mat(600, 800, MatType.CV_8UC4, Scalar.All(255)),
                Info = new ScreenCaptureInfo { ScreenInfo = new PluginCore.Rect(0, 0, 800, 600) }
            }
        ]);
        public ScreenCaptureResult CaptureScreenBytes(ScreenCaptureInfo info) => throw new NotSupportedException();

        public bool TryExcludeWindowFromCapture(nint windowHandle) => true;

        public (IDisposable Subscription, Func<bool>? ScrollDown)? WatchInput(PluginCore.Rect selection, int anchorX, int anchorY,
            Action takeOver, Action cancel)
        {
            TakeOver = takeOver;
            PressEscape = cancel;
            return (System.Reactive.Disposables.Disposable.Create(() => { TakeOver = null; PressEscape = null; }), AutoScrollStep);
        }

        public Task CaptureAsync(ScreenCaptureInfo info, Action<Mat> onFrame, CancellationToken finish,
            CancellationToken cancellationToken) => Task.Run(async () =>
            {
                ScrollingCaptureStarts++;
                try
                {
                    while (true)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var finalSample = finish.IsCancellationRequested;
                        ScrollingCapture?.Invoke(onFrame);
                        if (finalSample) return;
                        await Task.Delay(75, cancellationToken);
                    }
                }
                finally
                {
                    ScrollingCaptureStopped = finish.IsCancellationRequested || cancellationToken.IsCancellationRequested;
                }
            }, cancellationToken);
    }
}
