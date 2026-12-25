using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using Kitopia.Feature.Avalonia.DeviceCommunication.ViewModels;
using Kitopia.Feature.Avalonia.DeviceCommunication.Views;
using Kitopia.Feature.DeviceCommunication.Application;
using Kitopia.Feature.Localization;

namespace KitopiaTest.DeviceCommunication;

[TestClass]
[DoNotParallelize]
public sealed class FileChatMessageLayoutTests
{
    [TestMethod]
    public async Task IncomingCard_WaitingToCompleted_UpdatesStatusProgressAndActions()
    {
        await HeadlessTest.RunAsync(() =>
        {
            var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".zip");
            FileChatMessageItem? cancelledItem = null;
            var item = new FileChatMessageItem("archive.zip", 1024, false, DateTimeOffset.Now)
            {
                TrackingTransferId = Guid.NewGuid(), LocalFilePath = path,
                CancelCommand = new RelayCommand<FileChatMessageItem>(value => cancelledItem = value)
            };
            var page = new DeviceCommunicationPage();
            page.Content = new ItemsControl
            {
                ItemsSource = new[] { item },
                ItemTemplate = new ChatMessageTemplateSelector
                {
                    FileMessageTemplate = (IDataTemplate)page.FindResource("FileChatMessageTemplate")!
                }
            };
            var window = new Window { Width = 400, Height = 300, Content = page };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var card = window.GetVisualDescendants().OfType<Border>()
                    .Single(border => border.IsEffectivelyVisible && border.Parent is Grid { Name: "FileMessageRoot" });
                var progress = card.GetVisualDescendants().OfType<ProgressBar>().Single();
                var state = card.GetVisualDescendants().OfType<TextBlock>()
                    .Single(text => text.Text == Lang.Get("lang.kitopia.waiting_to_receive"));
                Assert.IsFalse(progress.IsVisible);
                Assert.IsTrue(item.CanHandleIncomingOffer);
                var flyout = (MenuFlyout)card.ContextFlyout!;
                flyout.ShowAt(card);
                Dispatcher.UIThread.RunJobs();
                var open = flyout.Items.OfType<MenuItem>().Single(menu => Equals(menu.Header, Lang.Get("lang.kitopia.open")));
                var cancel = flyout.Items.OfType<MenuItem>().Single(menu => Equals(menu.Header, Lang.Get("lang.kitopia.cancel_transfer")));
                Assert.IsFalse(open.IsEnabled);

                item.Status = FileTransferStatus.Accepted;
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(progress.IsVisible);
                Assert.AreEqual(item.StateText, state.Text);
                Assert.IsFalse(item.CanHandleIncomingOffer);

                item.Status = FileTransferStatus.InProgress;
                item.ReceiveProgress = 0.5;
                item.TransferSpeedBytesPerSecond = 2.5 * 1024 * 1024;
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(progress.IsVisible);
                Assert.AreEqual(0.5, progress.Value);
                Assert.AreEqual(Lang.Format("lang.kitopia.receiving_value_value", "2.5 MB/s", "50"), state.Text);
                Assert.IsTrue(cancel.IsVisible);
                cancel.Command!.Execute(cancel.CommandParameter);
                Assert.AreSame(item, cancelledItem);
                Assert.IsFalse(open.IsEnabled);
                Assert.IsFalse(item.CanHandleIncomingOffer);

                File.WriteAllText(path, "received");
                item.Status = FileTransferStatus.Completed;
                Dispatcher.UIThread.RunJobs();
                Assert.IsFalse(progress.IsVisible);
                Assert.AreEqual(Lang.Get("lang.kitopia.saved"), state.Text);
                Assert.IsTrue(open.IsEnabled);
                Assert.IsFalse(cancel.IsVisible);
            }
            finally
            {
                window.Close();
                File.Delete(path);
            }
        });
    }
}
