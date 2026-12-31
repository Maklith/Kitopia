using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Kitopia.Desktop.Controls;
using Kitopia.Desktop.Services;

namespace KitopiaTest.Services;

[TestClass]
[DoNotParallelize]
public sealed class ThemeChangeTests
{
    internal static void InstallPlatformSettings()
    {
        // Avalonia 12 hides platform registration APIs in its reference assemblies.
        var locator = typeof(AvaloniaLocator).GetProperty("CurrentMutable")!.GetValue(null)!;
        var settings = DispatchProxy.Create<IPlatformSettings, TestPlatformSettings>();
        ((TestPlatformSettings)settings).Platform = (IPlatformSettings)typeof(AvaloniaLocator)
            .GetMethod("GetService")!.Invoke(locator, [typeof(IPlatformSettings)])!;
        var registration = typeof(AvaloniaLocator).GetMethod("Bind")!.MakeGenericMethod(typeof(IPlatformSettings))
            .Invoke(locator, null)!;
        registration.GetType().GetMethod("ToConstant")!.MakeGenericMethod(typeof(IPlatformSettings))
            .Invoke(registration, [settings]);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task FollowSys_ManualThemeSelected_AppliesCurrentSystemThemeAndTracksChanges(bool systemDark, bool backgroundThread)
    {
        await HeadlessTest.RunAsync(async () =>
        {
            var application = Application.Current!;
            SetSystemTheme(systemDark);
            var service = new ThemeChange();
            service.changeTo(systemDark ? "theme_light" : "theme_dark");
            Dispatcher.UIThread.RunJobs();
            var window = new Window();
            try
            {
                window.Show();
                Assert.AreEqual(systemDark ? ThemeVariant.Light : ThemeVariant.Dark, window.ActualThemeVariant);

                if (backgroundThread)
                    await Task.Run(() => service.followSys(true));
                else
                    service.followSys(true);
                Dispatcher.UIThread.RunJobs();

                Assert.AreEqual(systemDark ? ThemeVariant.Dark : ThemeVariant.Light, application.ActualThemeVariant);
                Assert.AreEqual(application.ActualThemeVariant, window.ActualThemeVariant);
                Assert.AreEqual(systemDark, service.isDark());

                SetSystemTheme(!systemDark);
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(systemDark ? ThemeVariant.Light : ThemeVariant.Dark, window.ActualThemeVariant);
                Assert.AreEqual(!systemDark, service.isDark());
            }
            finally
            {
                window.Close();
            }
            return true;
        }, HeadlessTest.Profile.Theme);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task FollowSys_Disabled_RetainsCurrentThemeUntilManualSelection(bool systemDark)
    {
        await HeadlessTest.RunAsync(() =>
        {
            var application = Application.Current!;
            var service = new ThemeChange();
            SetSystemTheme(systemDark);
            service.followSys(true);
            Dispatcher.UIThread.RunJobs();

            service.followSys(false);
            Dispatcher.UIThread.RunJobs();
            SetSystemTheme(!systemDark);
            Dispatcher.UIThread.RunJobs();
            Assert.AreEqual(systemDark ? ThemeVariant.Dark : ThemeVariant.Light, application.ActualThemeVariant);

            service.changeTo(systemDark ? "theme_light" : "theme_dark");
            Dispatcher.UIThread.RunJobs();
            SetSystemTheme(systemDark);
            Dispatcher.UIThread.RunJobs();
            Assert.AreEqual(systemDark ? ThemeVariant.Light : ThemeVariant.Dark, application.ActualThemeVariant);
            Assert.AreEqual(!systemDark, service.isDark());
            return true;
        }, HeadlessTest.Profile.Theme);
    }

    private static void SetSystemTheme(bool dark)
        => SetSystemColors(dark, Color.FromRgb(0, 100, 250));

    private static void SetSystemColors(bool dark, Color accent)
    {
        var settings = (TestPlatformSettings)Application.Current!.PlatformSettings!;
        settings.Colors = new PlatformColorValues
        {
            ThemeVariant = dark ? PlatformThemeVariant.Dark : PlatformThemeVariant.Light,
            AccentColor1 = accent
        };
        typeof(DefaultPlatformSettings).GetMethod("OnColorValuesChanged", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(settings.Platform, [settings.Colors]);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task SetAccentColor_FollowSystem_AppliesCurrentColorAndTracksChanges(bool dark, bool backgroundThread)
    {
        await HeadlessTest.RunAsync(async () =>
        {
            var application = Application.Current!;
            var firstColor = Color.Parse("#107C41");
            SetSystemColors(dark, firstColor);
            using var service = new ThemeChange();
            if (backgroundThread)
                await Task.Run(() => service.SetAccentColor(true, "#0064FA"));
            else
                service.SetAccentColor(true, "#0064FA");
            Dispatcher.UIThread.RunJobs();
            var button = new Button
            {
                Theme = (ControlTheme)application.FindResource("SolidButton")!, Classes = { "Primary" },
                Content = "Primary", Width = 150, Height = 32
            };
            var window = new Window { Content = button };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var firstClientBrush = (ISolidColorBrush)application.FindResource(application.ActualThemeVariant, "KitopiaPrimaryBrush")!;
                var firstPrimary = firstClientBrush.Color;
                var firstBrush = button.Background;
                Assert.AreEqual(firstColor.ToHsl().H, firstPrimary.ToHsl().H, 1.0);
                if (!dark)
                    Assert.AreEqual(firstColor, firstPrimary);
                Assert.AreEqual(firstPrimary, ((ISolidColorBrush)button.Background!).Color,
                    "Semi controls must use the same accent as Kitopia controls.");

                var nextColor = Color.Parse("#C42B1C");
                SetSystemColors(dark, nextColor);
                Dispatcher.UIThread.RunJobs();
                var nextPrimary = ((ISolidColorBrush)application.FindResource(application.ActualThemeVariant, "KitopiaPrimaryBrush")!).Color;
                Assert.AreNotEqual(firstPrimary, nextPrimary);
                Assert.AreEqual(nextColor.ToHsl().H, nextPrimary.ToHsl().H, 1.0);
                Assert.AreEqual(nextPrimary, ((ISolidColorBrush)button.Background!).Color,
                    "Existing controls must refresh when the system accent changes.");
                Assert.AreSame(firstBrush, button.Background, "Accent updates must retain existing brushes.");
                Assert.AreSame(firstClientBrush, application.FindResource(application.ActualThemeVariant, "KitopiaPrimaryBrush"),
                    "Kitopia tokens must update through their base colors without replacing brushes.");

                var presenter = button.GetVisualDescendants().OfType<ContentPresenter>()
                    .Single(item => item.Name == "PART_ContentPresenter");
                var point = button.TranslatePoint(new Point(10, 10), window)!.Value;
                window.MouseMove(point);
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(((ISolidColorBrush)application.FindResource(application.ActualThemeVariant, "KitopiaPrimaryHoverBrush")!).Color,
                    ((ISolidColorBrush)presenter.Background!).Color);
                window.MouseDown(point, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(((ISolidColorBrush)application.FindResource(application.ActualThemeVariant, "KitopiaPrimaryActiveBrush")!).Color,
                    ((ISolidColorBrush)presenter.Background!).Color);
                window.MouseUp(point, MouseButton.Left);
                window.MouseMove(new Point(0, 0));
                Dispatcher.UIThread.RunJobs();

                service.Dispose();
                SetSystemColors(dark, firstColor);
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(nextPrimary, ((ISolidColorBrush)button.Background!).Color);
            }
            finally
            {
                window.Close();
            }
            return true;
        }, HeadlessTest.Profile.Theme);
    }

    [TestMethod]
    public async Task SetAccentColor_CustomColor_PreservesSelectionAcrossSystemChangesAndThemeSwitches()
    {
        await HeadlessTest.RunAsync(() =>
        {
            var application = Application.Current!;
            using var service = new ThemeChange();
            SetSystemColors(false, Color.Parse("#C42B1C"));
            service.SetAccentColor(true, "#0064FA");
            Dispatcher.UIThread.RunJobs();
            service.SetAccentColor(false, "#107C41");
            Dispatcher.UIThread.RunJobs();
            var customColor = Color.Parse("#107C41");
            Assert.AreEqual(customColor, ((ISolidColorBrush)application.FindResource("SemiColorPrimary")!).Color);
            SetSystemColors(false, Color.Parse("#0064FA"));
            Dispatcher.UIThread.RunJobs();
            Assert.AreEqual(customColor, ((ISolidColorBrush)application.FindResource("KitopiaPrimaryBrush")!).Color);
            service.changeTo("theme_dark");
            Dispatcher.UIThread.RunJobs();
            var darkColor = ((ISolidColorBrush)application.FindResource(application.ActualThemeVariant, "KitopiaPrimaryBrush")!).Color;
            Assert.IsTrue(darkColor.ToHsl().L > customColor.ToHsl().L);
            Assert.AreEqual(darkColor, ((ISolidColorBrush)application.FindResource(application.ActualThemeVariant, "SemiColorPrimary")!).Color);
            service.changeTo("theme_light");
            Dispatcher.UIThread.RunJobs();
            Assert.AreEqual(customColor, ((ISolidColorBrush)application.FindResource("KitopiaPrimaryBrush")!).Color);
            service.SetAccentColor(false, "invalid");
            Dispatcher.UIThread.RunJobs();
            Assert.AreEqual(Color.Parse("#0064FA"), ((ISolidColorBrush)application.FindResource("KitopiaPrimaryBrush")!).Color);
            return true;
        }, HeadlessTest.Profile.Theme);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AccentResources_BasePaletteChanged_RefreshesExistingBrushesInExplicitTheme(bool dark)
    {
        await HeadlessTest.RunAsync(() =>
        {
            var application = Application.Current!;
            using var service = new ThemeChange();
            service.SetAccentColor(false, "#107C41");
            service.changeTo(dark ? "theme_light" : "theme_dark");
            Dispatcher.UIThread.RunJobs();
            var variant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
            var brushes = new[]
            {
                "KitopiaPrimaryBrush", "KitopiaBadgeCurrentForeground", "KitopiaBadgeTagForeground",
                "KitopiaAvatarForeground", "ToggleSwitchContainerCheckedDefaultBackground",
                "ToggleSwitchContainerCheckedDisabledBackground",
                "KitopiaPrimaryHoverBrush", "ToggleSwitchContainerCheckedPointeroverBackground",
                "KitopiaPrimaryActiveBrush", "ToggleSwitchContainerCheckedPressedBackground",
                "KitopiaPrimaryLightBrush", "KitopiaBadgeCurrentBackground", "KitopiaBadgeTagBackground",
                "KitopiaAvatarBackground", "ListBoxItemSelectedBackground",
                "KitopiaBadgeTagHoverBackground", "ListBoxItemSelectedPointeroverBackground"
            }.ToDictionary(key => key, key => (ISolidColorBrush)application.FindResource(variant, key)!);
            var button = new Button
            {
                Theme = (ControlTheme)application.FindResource("SolidButton")!, Classes = { "Primary" },
                Content = "Primary", Width = 150, Height = 32
            };
            var window = new Window { RequestedThemeVariant = variant, Content = button };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var primary = Color.Parse("#CB7854");
                var hover = Color.Parse("#B86542");
                var active = Color.Parse("#A45230");
                var light = dark ? primary : Color.Parse("#FBE9E1");
                var lightHover = dark ? primary : Color.Parse("#F4D2C4");
                var resources = (IResourceDictionary)application.Resources.ThemeDictionaries[dark ? ThemeVariant.Dark : ThemeVariant.Default];
                resources["KitopiaAccentColor"] = primary;
                resources["KitopiaAccentHoverColor"] = hover;
                resources["KitopiaAccentActiveColor"] = active;
                if (!dark)
                {
                    resources["KitopiaAccentLightColor"] = light;
                    resources["KitopiaAccentLightHoverColor"] = lightHover;
                }
                Dispatcher.UIThread.RunJobs();

                foreach (var (key, brush) in brushes)
                {
                    Assert.AreSame(brush, application.FindResource(variant, key), key);
                    var expected = key switch
                    {
                        "KitopiaPrimaryHoverBrush" or "ToggleSwitchContainerCheckedPointeroverBackground" => hover,
                        "KitopiaPrimaryActiveBrush" or "ToggleSwitchContainerCheckedPressedBackground" => active,
                        "KitopiaBadgeTagHoverBackground" or "ListBoxItemSelectedPointeroverBackground" => lightHover,
                        "KitopiaPrimaryLightBrush" or "KitopiaBadgeCurrentBackground" or "KitopiaBadgeTagBackground"
                            or "KitopiaAvatarBackground" or "ListBoxItemSelectedBackground" => light,
                        _ => primary
                    };
                    Assert.AreEqual(expected, brush.Color, key);
                }
                Assert.AreEqual(dark ? 0.15 : 1, brushes["KitopiaAvatarBackground"].Opacity);
                Assert.AreEqual(dark ? 0.22 : 1, brushes["KitopiaBadgeTagHoverBackground"].Opacity);
                Assert.AreEqual(0.4, brushes["ToggleSwitchContainerCheckedDisabledBackground"].Opacity);
                Assert.AreEqual(primary, ((ISolidColorBrush)button.Background!).Color,
                    "The window's explicit theme must retain its own palette when the application uses another theme.");
            }
            finally
            {
                window.Close();
            }
            return true;
        }, HeadlessTest.Profile.Theme);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ToggleSwitch_CheckedStates_UseAccentColorsAndTrackChanges(bool dark)
    {
        await HeadlessTest.RunAsync(async () =>
        {
            var application = Application.Current!;
            var firstColor = Color.Parse("#7C3AED");
            SetSystemColors(dark, firstColor);
            using var service = new ThemeChange();
            service.changeTo(dark ? "theme_dark" : "theme_light");
            service.SetAccentColor(true, "#0064FA");
            Dispatcher.UIThread.RunJobs();

            var toggleSwitch = new ToggleSwitch
            {
                IsChecked = true,
                OnContent = null,
                OffContent = null,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top
            };
            var window = new Window { Width = 200, Height = 100, Content = toggleSwitch };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();

                var variant = application.ActualThemeVariant;
                var primaryBrush = (ISolidColorBrush)application.FindResource(variant, "KitopiaPrimaryBrush")!;
                var hoverBrush = (ISolidColorBrush)application.FindResource(variant, "KitopiaPrimaryHoverBrush")!;
                var activeBrush = (ISolidColorBrush)application.FindResource(variant, "KitopiaPrimaryActiveBrush")!;

                var container = toggleSwitch.GetVisualDescendants().OfType<Border>()
                    .Single(b => b.Name == "SwitchBackgroundBorder");
                var point = container.TranslatePoint(new Point(container.Bounds.Width / 2, container.Bounds.Height / 2), window)!.Value;

                // Default checked state must use accent color, not Semi green.
                Assert.AreEqual(primaryBrush.Color, ((ISolidColorBrush)container.Background!).Color);

                // Pointerover checked state.
                window.MouseMove(point);
                await Task.Delay(250);
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(toggleSwitch.IsPointerOver, "ToggleSwitch should be pointerover.");
                Assert.AreEqual(hoverBrush.Color, ((ISolidColorBrush)container.Background!).Color);

                // Pressed checked state.
                window.MouseDown(point, MouseButton.Left);
                await Task.Delay(250);
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(activeBrush.Color, ((ISolidColorBrush)container.Background!).Color);
                window.MouseUp(point, MouseButton.Left);
                window.MouseMove(new Point(0, 0));
                await Task.Delay(250);
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(false, toggleSwitch.IsChecked);

                // Re-check and verify system accent change updates existing checked ToggleSwitch.
                toggleSwitch.IsChecked = true;
                var nextColor = Color.Parse("#C42B1C");
                SetSystemColors(dark, nextColor);
                await Task.Delay(250);
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                Dispatcher.UIThread.RunJobs();
                var nextPrimary = ((ISolidColorBrush)application.FindResource(variant, "KitopiaPrimaryBrush")!).Color;
                Assert.AreEqual(nextPrimary, ((ISolidColorBrush)container.Background!).Color);

                // Disabled checked state uses accent disabled brush, not Semi green.
                toggleSwitch.IsEnabled = false;
                await Task.Delay(250);
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                Dispatcher.UIThread.RunJobs();
                var disabledBrush = (ISolidColorBrush)container.Background!;
                Assert.AreEqual(nextPrimary, disabledBrush.Color);
                Assert.AreEqual(0.4, disabledBrush.Opacity);
            }
            finally
            {
                window.Close();
            }
            return true;
        }, HeadlessTest.Profile.Theme);
    }

    [TestMethod]
    public Task DesktopFont_ThemeUsesEmbeddedRegularAndRealBold() =>
        HeadlessTest.RunAsync(() =>
        {
            var family = (FontFamily)Application.Current!.FindResource("DefaultFontFamily")!;
            Assert.AreEqual(FontManager.Current.DefaultFontFamily, family);
            Assert.AreEqual("HarmonyOS Sans SC", family.Name);
            Assert.StartsWith("avares://Kitopia.Desktop/Assets/", family.ToString(), StringComparison.OrdinalIgnoreCase);
            CollectionAssert.AreEquivalent(new[] { FontWeight.Normal, FontWeight.Bold },
                family.FamilyTypefaces.Select(typeface => typeface.Weight).ToArray());

            foreach (var weight in new[] { FontWeight.Normal, FontWeight.Medium, FontWeight.SemiBold, FontWeight.Bold })
            {
                var face = new Typeface(family, weight: weight).GlyphTypeface;
                Assert.AreEqual(family.Name, face.FamilyName);
                Assert.AreEqual(weight >= FontWeight.SemiBold ? FontWeight.Bold : FontWeight.Normal, face.Weight);
                Assert.AreEqual(FontSimulations.None, face.FontSimulations);
                Assert.IsTrue(face.CharacterToGlyphMap.TryGetGlyph('搜', out _));
                Assert.IsTrue(FontManager.Current.TryMatchCharacter('搜', FontStyle.Normal, weight,
                    FontStretch.Normal, null, null, out var fallback));
                Assert.AreSame(face, fallback.GlyphTypeface);
            }

            return Task.CompletedTask;
        }, HeadlessTest.Profile.Theme);

    [TestMethod]
    public Task FontIcon_InBoldButton_UsesNormalWeightForRegularAndFilledGlyphs() =>
        HeadlessTest.RunAsync(() =>
        {
            var icon = new FontIcon { Glyph = "\uf6aa", GlyphFilled = "\uf6b3" };
            var button = new Button { FontWeight = FontWeight.Bold, Content = icon };
            var window = new Window { Content = button };
            try
            {
                window.Show();
                var glyph = icon.GetVisualDescendants().OfType<TextBlock>().Single();
                Assert.AreEqual(FontWeight.Normal, glyph.FontWeight);
                Assert.AreEqual(icon.Glyph, glyph.Text);
                var regular = glyph.FontFamily;

                icon.IsFilled = true;
                window.UpdateLayout();
                Assert.AreNotEqual(regular, glyph.FontFamily);
                Assert.AreEqual(icon.GlyphFilled, glyph.Text);
                Assert.AreEqual(FontWeight.Normal, glyph.FontWeight);
                Assert.AreEqual(FontWeight.Bold, button.FontWeight);

                icon.FontWeight = FontWeight.SemiBold;
                Assert.AreEqual(FontWeight.SemiBold, glyph.FontWeight);
            }
            finally
            {
                window.Close();
            }
        });

    private class TestPlatformSettings : DispatchProxy
    {
        public IPlatformSettings Platform { get; set; } = null!;
        public PlatformColorValues Colors { get; set; } = new();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod!.Name == nameof(IPlatformSettings.GetColorValues) ? Colors : targetMethod.Invoke(Platform, args);
    }
}
