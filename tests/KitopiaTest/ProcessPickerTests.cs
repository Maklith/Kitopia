using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Kitopia.Desktop.Features.ViewModel.Windows;
using Kitopia.Desktop.Windows;

namespace KitopiaTest;

[TestClass, DoNotParallelize]
public sealed class ProcessPickerTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task Open_SlowSnapshot_RendersBeforeResultsAndVirtualizesRows()
    {
        await using var session = HeadlessUnitTestSession.StartNew(typeof(MouseHotKeyTests));
        await session.Dispatch<bool>(async () =>
        {
            using var release = new ManualResetEventSlim();
            var model = new ProcessPickerWindowViewModel(token =>
            {
                Assert.IsFalse(Dispatcher.UIThread.CheckAccess());
                Assert.IsTrue(release.Wait(TimeSpan.FromSeconds(10), token));
                return Enumerable.Range(1, 500).Select(i => new ProcessPickerNode(i, i == 1 ? 0 : 1,
                    i == 1 ? "Editor" : $"Worker {i}", $"C:\\Apps\\Editor\\Worker{i}.exe"));
            });
            var owner = new Window();
            var window = new ProcessPickerWindow { DataContext = model };
            try
            {
                owner.Show();
                var result = window.ShowDialog<string?>(owner);
                using var loading = window.CaptureRenderedFrame();
                Assert.IsNotNull(loading);
                Assert.IsTrue(model.RefreshCommand.IsRunning);
                Assert.IsEmpty(model.Rows);
                release.Set();
                await model.RefreshCommand.ExecutionTask!;
                Dispatcher.UIThread.RunJobs();
                var list = window.FindControl<ListBox>("Results")!;
                Assert.HasCount(500, model.Rows);
                Assert.IsTrue(model.Rows[1].Indent.Left > 0);
                list.SelectedIndex = 1;
                using var frame = window.CaptureRenderedFrame();
                Assert.IsNotNull(frame);
                var screenshot = Path.Combine(TestContext.TestRunDirectory!, "kitopia-process-picker.png");
                frame.Save(screenshot);
                TestContext.AddResultFile(screenshot);
                Assert.IsTrue(list.GetVisualDescendants().OfType<ListBoxItem>().Count() is > 0 and < 50);
                model.Toggle(model.Rows[0]);
                Assert.HasCount(1, model.Rows);
                Assert.IsNull(model.SelectedNode);
                window.FindControl<TextBox>("SearchBox")!.Text = "worker42.exe";
                Assert.AreEqual(42, model.Rows.Single().ProcessId);
                list.SelectedIndex = 0;
                window.GetVisualDescendants().OfType<Button>().Single(b => b.IsDefault)
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.AreEqual("Worker 42", await result.WaitAsync(TimeSpan.FromSeconds(3)));
            }
            finally
            {
                release.Set();
                window.Close();
                owner.Close();
            }
            return true;
        }, CancellationToken.None);
    }

#if WINDOWS
    [TestMethod]
    public void WindowsSnapshot_ContainsCurrentProcessWithParentAndPath()
    {
        var current = Kitopia.Desktop.Platform.Windows.Services.WindowsProcessSnapshot.Read(default)
            .Single(node => node.ProcessId == Environment.ProcessId);
        Assert.IsTrue(current.ParentId > 0);
        Assert.AreEqual(Path.GetFileNameWithoutExtension(Environment.ProcessPath), current.ProcessName, true);
        Assert.AreEqual(Environment.ProcessPath, current.Path, true);
    }
#endif
}
