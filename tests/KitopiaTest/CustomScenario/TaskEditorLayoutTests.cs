using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Messaging;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Features.CustomScenario.ViewModels.TaskEditor;
using Kitopia.Desktop.Windows.TaskEditors;
using Kitopia.Feature.Localization;
using NodifyM.Avalonia.Controls;
using PluginCore;
using PluginCore.CustomScenario;

namespace KitopiaTest.CustomScenario;

[TestClass]
[DoNotParallelize]
public sealed class TaskEditorLayoutTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task Variables_NarrowSidebar_ShowsFullWidthInputsAndBothVariableActions()
    {
        await using var session = HeadlessUnitTestSession.StartNew(typeof(MouseHotKeyTests));
        await session.Dispatch(() =>
        {
            var previous = Lang.Current.Language;
            var application = Application.Current!;
            var previousTheme = application.RequestedThemeVariant;
            var model = new TaskEditorViewModel();
            var window = new TaskEditor
            {
                WindowState = WindowState.Normal, Width = 960, Height = 800,
                DataContext = model
            };
            try
            {
                model.ActionSurfaceOptions.Single(option => option.Surface == ActionSurface.ScreenCapture).IsSelected = true;
                model.Scenario.Values.Add("long_variable_name_for_layout", new CustomScenarioValue(typeof(string), null!));
                model.Scenario.TempValue.Add("counter", new CustomScenarioValue(typeof(object), null!));
                var sidebar = window.FindControl<Border>("Border")!;
                var column = ((Grid)sidebar.Parent!).ColumnDefinitions[0];
                column.Width = new GridLength(column.MinWidth);
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var canvas = window.FindControl<NodifyEditor>("Editor")!;
                var run = window.GetVisualDescendants().OfType<Button>().Single(b => b.Command == model.VerifyNodeCommand);
                var tabs = (TabControl)sidebar.Child!;
                foreach (var (language, theme) in new[] { ("zh-CN", ThemeVariant.Light), ("en-US", ThemeVariant.Dark) })
                {
                    Lang.Current.UseLanguage(language);
                    application.RequestedThemeVariant = theme;
                    foreach (var index in new[] { 0, 1 })
                    {
                        tabs.SelectedIndex = index;
                        Dispatcher.UIThread.RunJobs();
                        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                        using var frame = window.CaptureRenderedFrame();
                        Assert.IsNotNull(frame);
                        var path = Path.Combine(TestContext.TestRunDirectory!, $"editor-{language}-{index}.png");
                        frame.Save(path);
                        TestContext.AddResultFile(path);
                    }

                    Assert.AreEqual(theme, window.ActualThemeVariant);
                    var actions = sidebar.GetVisualDescendants().OfType<TaskEditorValueToScenarioMethodNode>()
                        .Where(action => action.IsEffectivelyVisible).ToArray();
                    CollectionAssert.AreEquivalent(new[]
                    {
                        ScenarioMethodType.InputVariableGet, ScenarioMethodType.InputVariableGet,
                        ScenarioMethodType.VariableGet, ScenarioMethodType.VariableSet,
                        ScenarioMethodType.TempVariableGet, ScenarioMethodType.TempVariableSet
                    }, actions.Select(a => ((ScenarioMethodNode)a.Node).ScenarioMethod.Type).ToArray());
                    foreach (var action in actions)
                    {
                        var node = action.GetVisualDescendants().OfType<Node>().Single();
                        Assert.AreSame(action.Node, node.DataContext);
                        var type = ((ScenarioMethodNode)action.Node).ScenarioMethod.Type;
                        var set = type is ScenarioMethodType.VariableSet or ScenarioMethodType.TempVariableSet;
                        var label = node.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("value-action"));
                        Assert.AreEqual(Lang.Get(set ? "lang.kitopia.editor.set" : "lang.kitopia.get"), label.Text);
                        Assert.IsTrue(label.Bounds.Width > 0 && label.Bounds.Width < node.Bounds.Width);
                        if (type == ScenarioMethodType.InputVariableGet)
                            Assert.IsTrue(node.Bounds.Width > sidebar.Bounds.Width * 0.75);
                    }

                    var details = run.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("toolbar-detail"));
                    Assert.IsTrue(details.IsEffectivelyVisible);
                    column.Width = new GridLength(column.MaxWidth);
                    Dispatcher.UIThread.RunJobs();
                    Assert.IsFalse(details.IsEffectivelyVisible);
                    var bottomRight = run.TranslatePoint(new Point(run.Bounds.Width, run.Bounds.Height), canvas)!.Value;
                    Assert.IsTrue(bottomRight.Y <= 0 && bottomRight.X <= canvas.Bounds.Width);
                    column.Width = new GridLength(column.MinWidth);
                }
            }
            finally
            {
                model.IsModified = false;
                window.Close();
                WeakReferenceMessenger.Default.UnregisterAll(model);
                model.Scenario.Dispose();
                Lang.Current.UseLanguage(previous);
                application.RequestedThemeVariant = previousTheme;
            }
            return Task.CompletedTask;
        }, CancellationToken.None);
    }
}
