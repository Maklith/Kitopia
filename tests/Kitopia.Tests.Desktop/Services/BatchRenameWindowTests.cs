using System.Reflection;
using KitopiaEx.BatchRename;
using KitopiaEx.Actions;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.Media;
using HostKitopia = PluginCore.Kitopia;

namespace KitopiaTest.Services;

[TestClass]
[DoNotParallelize]
public sealed class BatchRenameWindowTests
{
    [TestMethod]
    public async Task AnalyzeInputData_Action_ReusesWindowAndImportsDistinctFiles()
    {
        var directory = Path.Combine(Path.GetTempPath(), "Kitopia rename entry " + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var originalHost = HostKitopia.ServiceProvider;
        using var services = new ServiceCollection().AddSingleton<Ffmpeg>().BuildServiceProvider();
        HostKitopia.ServiceProvider = services;
        try
        {
            var first = Path.Combine(directory, "first.txt");
            var second = Path.Combine(directory, "second.txt");
            File.WriteAllText(first, "first");
            File.WriteAllText(second, "second");
            var action = new BatchRenameAction();
            var suggestions = action.GetSuggestions(new ActionContext(ActionOrigin.Search,
                new Dictionary<string, object?> { ["files"] = new[] { first } })).ToArray();
            Assert.AreEqual("kitopiaex/batch-rename", action.Definition.Id);
            Assert.AreEqual(1, suggestions.Length);
            var opened = await HeadlessTest.RunAsync(async () =>
            {
                await action.ExecuteAsync(new ActionContext(ActionOrigin.Search, suggestions[0].Values));
                await BatchRenameWindow.OpenFilesAsync([first, second]);
                var window = (BatchRenameWindow)typeof(BatchRenameWindow)
                    .GetProperty("Current", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
                try
                {
                    Assert.AreEqual(2, ((BatchRenameViewModel)window.DataContext!).Items.Count);
                    await BatchRenameWindow.OpenFilesAsync([first]);
                    Assert.AreSame(window, typeof(BatchRenameWindow)
                        .GetProperty("Current", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null));
                }
                finally { window.Close(); }
                return true;
            });
            Assert.IsTrue(opened);
        }
        finally
        {
            HostKitopia.ServiceProvider = originalHost;
            Directory.Delete(directory, recursive: true);
        }
    }
}
