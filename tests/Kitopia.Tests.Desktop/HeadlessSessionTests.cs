using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Kitopia.Desktop.Controls;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Feature.Avalonia.Localization;
using Kitopia.Feature.Localization;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;

namespace KitopiaTest;

[TestClass]
[DoNotParallelize]
public sealed class HeadlessSessionTests
{
    [TestMethod]
    public async Task RunAsync_FailedTeardown_RestoresGlobalsAndReusesOnlyTheUiThread()
    {
        var services = ServiceManager.Services;
        var configs = ConfigManger.Configs;
        var language = Lang.Current.Language;
        var failure = new InvalidOperationException("deliberate teardown failure");
        Application? previous = null;
        var threadId = 0;
        var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => HeadlessTest.RunAsync(async () =>
        {
            previous = Application.Current;
            threadId = Environment.CurrentManagedThreadId;
            using var temporary = new ServiceCollection().BuildServiceProvider();
            ServiceManager.Services = temporary;
            ConfigManger.Configs = new();
            Lang.Current.UseLanguage(language == "en-US" ? "zh-CN" : "en-US");
            var window = new Window();
            try
            {
                window.Show();
                await Task.Yield();
                Dispatcher.UIThread.VerifyAccess();
            }
            finally
            {
                window.Close();
                throw failure;
            }
        }));
        Assert.AreSame(failure, error);
        Assert.AreSame(services, ServiceManager.Services);
        Assert.AreSame(configs, ConfigManger.Configs);
        Assert.AreEqual(language, Lang.Current.Language);

        await HeadlessTest.RunAsync(() =>
        {
            var application = Application.Current!;
            Assert.IsNotNull(previous);
            Assert.AreNotSame(previous, application);
            Assert.AreNotSame(previous.Dispatcher, application.Dispatcher);
            Assert.AreSame(Dispatcher.UIThread, application.Dispatcher);
            Assert.AreEqual(threadId, Environment.CurrentManagedThreadId,
                $"Headless UI thread changed: {threadId} -> {Environment.CurrentManagedThreadId}.");
            Assert.AreSame(services, ServiceManager.Services);
            Assert.AreSame(configs, ConfigManger.Configs);
            Assert.AreEqual(language, Lang.Current.Language);
        });
    }

    [TestMethod]
    public async Task LanguageChange_UpdatesOnlyCurrentApplicationResources()
    {
        const string key = "lang.kitopia.cancel";
        LanguageResources? previous = null;
        await HeadlessTest.RunAsync(() =>
        {
            Lang.Current.UseLanguage("zh-CN");
            previous = Application.Current!.Resources.MergedDictionaries.OfType<LanguageResources>().Single();
            Assert.AreEqual("取消", previous[key]);
        });
        await HeadlessTest.RunAsync(() =>
        {
            var current = Application.Current!.Resources.MergedDictionaries.OfType<LanguageResources>().Single();
            Assert.AreNotSame(previous, current);
            Lang.Current.UseLanguage("zh-CN");
            var oldValue = previous![key];
            Lang.Current.UseLanguage("en-US");
            Dispatcher.UIThread.RunJobs();
            Assert.AreEqual("Cancel", current[key]);
            Assert.AreEqual(oldValue, previous[key], "An earlier application's resources received a language change.");
        });
    }

    [TestMethod]
    public async Task HotKeyShow_ModelSharedAcrossDispatches_RefreshesOnlyCurrentControl()
    {
        var model = new HotKeyModel { IsEnabled = true, Type = HotKeyType.Keyboard };
        HotKeyShow? previous = null;
        var staleUpdates = 0;
        await HeadlessTest.RunAsync(() =>
        {
            previous = new HotKeyShow { HotKeyModel = model };
            previous.PropertyChanged += (_, e) =>
            {
                if (e.Property == HotKeyShow.IsMouseHotKeyProperty) staleUpdates++;
            };
        });
        await HeadlessTest.RunAsync(async () =>
        {
            var current = new HotKeyShow { HotKeyModel = model };
            var window = new Window { Content = current };
            try
            {
                window.Show();
                await Task.Run(() => model.Type = HotKeyType.Mouse);
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(current.IsMouseHotKey);
                Assert.AreEqual(0, staleUpdates);
                window.Content = null;
                model.Type = HotKeyType.Keyboard;
                Assert.IsTrue(current.IsMouseHotKey, "A detached control must not receive model changes.");
                window.Content = current;
                Assert.IsFalse(current.IsMouseHotKey, "Reattaching must refresh the model.");
            }
            finally
            {
                window.Close();
            }
        });
        GC.KeepAlive(previous);
    }
}
