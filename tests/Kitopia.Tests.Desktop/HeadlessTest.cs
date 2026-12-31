using System.Globalization;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Feature.Localization;
using KitopiaTest.Services;
using PluginCore;

[assembly: AvaloniaTestApplication(typeof(KitopiaTest.HeadlessTest))]
[assembly: AvaloniaTestIsolation(AvaloniaTestIsolationLevel.PerTest)]

namespace KitopiaTest;

[TestClass]
[DoNotParallelize]
public sealed class HeadlessTest
{
    internal enum Profile { Desktop, Theme, Approval, Icons }

    internal static ClassicDesktopStyleApplicationLifetime ApprovalLifetime =>
        Application.Current?.ApplicationLifetime as ClassicDesktopStyleApplicationLifetime
        ?? throw new AssertFailedException("The approval test requires HeadlessTest.Profile.Approval.");

    private static readonly Lazy<HeadlessUnitTestSession> Session = new(() =>
        HeadlessUnitTestSession.GetOrStartForAssembly(typeof(HeadlessTest).Assembly));

    // Dispatch captures ExecutionContext before setting up the per-test platform and application.
    private static readonly AsyncLocal<Profile> CurrentProfile = new();

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<Application>(() => CurrentProfile.Value switch
        {
            Profile.Approval => new McpTransportTests.ApprovalApp(),
            Profile.Icons => new Application(),
            _ => new Kitopia.Desktop.App()
        })
        .With(Kitopia.Desktop.Program.DesktopFonts)
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia()
        .AfterPlatformServicesSetup(_ =>
        {
            if (CurrentProfile.Value == Profile.Theme) ThemeChangeTests.InstallPlatformSettings();
        });

    internal static Task RunAsync(Action test) => RunAsync(() =>
    {
        test();
        return Task.CompletedTask;
    });

    internal static Task RunAsync(Func<Task> test, Profile profile = Profile.Desktop) => RunAsync(async () =>
    {
        await test();
        return true;
    }, profile);

    internal static Task<bool> RunAsync(Func<bool> test, Profile profile = Profile.Desktop) =>
        RunAsync(() => Task.FromResult(test()), profile);

    internal static async Task<T> RunAsync<T>(Func<Task<T>> test, Profile profile = Profile.Desktop)
    {
        var session = Session.Value;
        CurrentProfile.Value = profile;
        return await session.Dispatch<T>(async () =>
        {
            var services = ServiceManager.Services;
            var configs = ConfigManger.Configs;
            var language = Lang.Current.Language;
            var culture = CultureInfo.DefaultThreadCurrentUICulture;
            try
            {
                return await test();
            }
            finally
            {
                // Window teardown itself can throw before local cleanup restores these process-wide references.
                ServiceManager.Services = services;
                if (!ReferenceEquals(ConfigManger.Configs, configs)) ConfigManger.Configs = configs;
                try
                {
                    if (Lang.Current.Language != language) Lang.Current.UseLanguage(language);
                }
                finally
                {
                    CultureInfo.DefaultThreadCurrentUICulture = culture;
                }
            }
        }, CancellationToken.None);
    }

    [AssemblyCleanup]
    public static async Task CleanupAsync()
    {
        if (Session.IsValueCreated) await Session.Value.DisposeAsync();
    }
}
