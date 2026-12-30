using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Avalonia.Threading;
using Kitopia.Feature.Localization;
using Kitopia.Desktop.Features.Search.InputProcessing;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.Utils;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;

namespace Kitopia.Desktop.Features.Services.Plugin;

internal static class KitopiaActions
{
    private const ActionSurface CommonSurfaces = ActionSurface.Home | ActionSurface.Search |
                                                 ActionSurface.QuickMenu | ActionSurface.Scenario;

    internal static IReadOnlyList<IAction> Create(IServiceProvider? services = null) =>
    [
        new PathAnalyzer(),
        new MathAnalyzer(),
        new NavigateAction(Definition("kitopia/search", "lang.kitopia.quick_search", "lang.kitopia.find_and_launch_apps_files_and_actions", "lang.kitopia.search_and_windows", 0xf690, 10, CommonSurfaces), "search", services),
        new NavigateAction(Definition("kitopia/index", "lang.kitopia.file_and_app_index", "lang.kitopia.manage_the_local_index_and_everything_search", "lang.kitopia.search_and_windows", 0xf3ae, 20, CommonSurfaces), "search", services),
        new NavigateAction(Definition("kitopia/window-switcher", "lang.kitopia.window_switcher", "lang.kitopia.find_open_windows_by_title_and_switch_to_them", "lang.kitopia.search_and_windows", 0xf60a, 30, CommonSurfaces), "search", services),
        new WindowTopmostAction(services),
        new FilePreviewAction(services),
        new ScreenCaptureAction(services),
        new OcrAction(services),
        new FileLocksmithAction(services),
        new LanFileShareAction(services),
        new IndexAddAction(services),
        new NavigateAction(Definition("kitopia/device-chat", "lang.kitopia.device_chat_and_file_sharing", "lang.kitopia.send_text_images_files_and_clipboard_content_to_devices", "lang.kitopia.files_and_devices", 0xe975, 220, CommonSurfaces), "device/chat", services),
        new NavigateAction(Definition("kitopia/scenario", "lang.kitopia.custom_scenarios", "lang.kitopia.combine_triggers_and_actions_into_automated_scenarios", "lang.kitopia.automation_and_management", 0xe065, 300, CommonSurfaces), "scenario", services),
        new NavigateAction(Definition("kitopia/hotkey", "lang.kitopia.hotkey_manager", "lang.kitopia.manage_kitopia_s_global_hotkeys", "lang.kitopia.automation_and_management", 0xf4b9, 310, CommonSurfaces), "hotkey", services),
        new NavigateAction(Definition("kitopia/market", "lang.kitopia.plugin_marketplace", "lang.kitopia.browse_and_install_plugins", "lang.kitopia.automation_and_management", 0xf151, 320, CommonSurfaces), "market", services),
        new NavigateAction(Definition("kitopia/downloads", "lang.kitopia.download_center", "lang.kitopia.download_center_description", "lang.kitopia.automation_and_management", 0xe57b, 325, CommonSurfaces), "downloads", services),
        new NavigateAction(Definition("kitopia/plugin", "lang.kitopia.plugin_manager", "lang.kitopia.manage_installed_plugins_and_their_settings", "lang.kitopia.automation_and_management", 0xf60a, 330, CommonSurfaces), "plugin", services),
        new NavigateAction(Definition("kitopia/onnx", "lang.kitopia.onnx_models", "lang.kitopia.manage_onnx_models_for_ocr_and_other_features", "lang.kitopia.automation_and_management", 0xf83b, 340, CommonSurfaces), "onnx/model-manager", services),
        new NavigateAction(Definition("kitopia/index-status", "lang.kitopia.index_status", "lang.kitopia.inspect_and_rebuild_pinyin_text_and_image_sqlite_vec_indexes", "lang.kitopia.automation_and_management", 0xf105, 345, CommonSurfaces), "index/status", services),
        new NavigateAction(Definition("kitopia/settings", "lang.kitopia.settings_and_updates", "lang.kitopia.configure_themes_screenshots_search_and_integrations_and_check_for_updates", "lang.kitopia.automation_and_management", 0xf6aa, 350, CommonSurfaces), "settings", services)
    ];

    private static ActionDefinition Definition(
        string id, string name, string description, string category, int icon, int order,
        ActionSurface surfaces, params ActionInputDefinition[] inputs) => new()
    {
        Id = id,
        Name = name,
        Description = description,
        Category = category,
        IconSymbol = icon,
        Order = order,
        Surfaces = surfaces,
        Inputs = inputs
    };

    internal abstract class BuiltInAction(ActionDefinition definition, IServiceProvider? services) : IAction
    {
        public ActionDefinition Definition { get; } = definition;

        internal bool SupportsPlatform(ActionContext context)
        {
            var registrations = (services ?? ServiceManager.Services)?.GetService<IServiceProviderIsService>();
            bool Has<T>() => registrations?.IsService(typeof(T)) == true;
            return Definition.Id switch
            {
                "kitopia/hotkey" => Has<IHotKetImpl>(),
                "kitopia/window-switcher" or "kitopia/window-topmost" => Has<IWindowTool>(),
                "kitopia/mouse-quick" => Has<IMouseQuickWindowService>() && Has<IExplorerContextMenuService>(),
                "kitopia/ocr" when context.GetValue<ScreenCaptureResult>("capture").Source is not null => true,
                "kitopia/screenshot" or "kitopia/ocr" => Has<IScreenCaptureManager>() && Has<IScreenCaptureWindow>(),
                "kitopia/lan-file-share" => Has<ILanFileShareWindow>(),
                _ => true
            };
        }

        public virtual ActionAvailability GetAvailability(ActionContext context) => SupportsPlatform(context)
            ? ActionAvailability.Available
            : ActionAvailability.Unavailable(Lang.Get("lang.kitopia.this_feature_is_unavailable_on_this_platform"));

        public virtual IEnumerable<ActionSuggestion> GetSuggestions(ActionContext context)
        {
            if ((Definition.Surfaces & ActionSurface.Search) == 0 || string.IsNullOrWhiteSpace(context.Query))
                return [];

            var name = Lang.Get(Definition.Name);
            var idQuery = context.Query;
            var matchesId = idQuery is { } value && value.Contains('/') &&
                            Definition.Id.Contains(value, StringComparison.OrdinalIgnoreCase);
            return (context.MatchesQuery(name) || matchesId) && SupportsPlatform(context)
                ? [new ActionSuggestion(Definition.Name, context.Values, Definition.Description, Definition.IconSymbol)]
                : [];
        }

        public abstract ValueTask ExecuteAsync(ActionContext context, CancellationToken cancellationToken = default);

        protected IServiceProvider Services => services ?? ServiceManager.RequiredServices;

        protected static IReadOnlyList<string> GetFiles(ActionContext context) =>
            context.GetValue<IReadOnlyList<string>>("files") ??
            context.GetValue<IEnumerable<string>>("files")?.ToArray() ?? [];
    }

    private sealed class NavigateAction(ActionDefinition definition, string route, IServiceProvider? services)
        : BuiltInAction(definition, services)
    {
        public override async ValueTask ExecuteAsync(ActionContext context, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var navigation = Services.GetRequiredService<INavigationService>();
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                navigation.Navigate(route);
                if (context.Origin != ActionOrigin.Scenario)
                    navigation.Open("window/main");
            });
        }
    }

    private sealed class WindowTopmostAction(IServiceProvider? services) : BuiltInAction(Definition(
        "kitopia/window-topmost", "lang.kitopia.always_on_top", "lang.kitopia.toggle_always_on_top_for_a_selected_window",
        "lang.kitopia.search_and_windows", 0xf602, 40, CommonSurfaces), services)
    {
        public override ValueTask ExecuteAsync(ActionContext context, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Services.GetRequiredService<IWindowTool>().SelectAndSetWindowTopMost();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FilePreviewAction(IServiceProvider? services) : BuiltInAction(Definition(
        "kitopia/mouse-quick", "lang.kitopia.file_preview", "lang.kitopia.preview_images_documents_and_media_selected_in_explorer",
        "lang.kitopia.search_and_windows", 0xe5f3, 50,
        CommonSurfaces | ActionSurface.Explorer,
        new ActionInputDefinition("files", ActionInputType.Files, Multiple: true),
        new ActionInputDefinition("sourceWindow", ActionInputType.Window)), services)
    {
        public override ValueTask ExecuteAsync(ActionContext context, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var source = context.GetValue<nint>("sourceWindow");
            Services.GetRequiredService<IMouseQuickWindowService>().Open(source == 0 ? null : source, GetFiles(context));
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ScreenCaptureAction(IServiceProvider? services) : BuiltInAction(Definition(
        "kitopia/screenshot", "lang.kitopia.screenshot", "lang.kitopia.capture_and_annotate_screens_including_scrolling_areas",
        "lang.kitopia.screenshots_and_images", 0xf255, 100,
        CommonSurfaces), services)
    {
        public override ValueTask ExecuteAsync(ActionContext context, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Services.GetRequiredService<IScreenCaptureWindow>().CaptureScreen();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class OcrAction(IServiceProvider? services) : BuiltInAction(Definition(
        "kitopia/ocr", "lang.kitopia.ocr", "lang.kitopia.recognize_and_copy_text_from_a_screen_area_using_local_paddleocr",
        "lang.kitopia.screenshots_and_images", 0xea72, 110,
        CommonSurfaces | ActionSurface.ScreenCapture,
        new ActionInputDefinition("capture", ActionInputType.ScreenCapture, Required: true, RequestIfMissing: true)), services)
    {
        public override ActionAvailability GetAvailability(ActionContext context)
        {
            var availability = base.GetAvailability(context);
            if (!availability.IsAvailable) return availability;
            var ocr = Services.GetService<PluginCore.IOcrService>();
            return ocr is { IsAvailable: true }
                ? ActionAvailability.Available
                : ActionAvailability.Unavailable(Lang.Get("lang.kitopia.the_local_ocr_model_is_unavailable"));
        }

        public override async ValueTask ExecuteAsync(ActionContext context, CancellationToken cancellationToken = default)
        {
            var capture = context.GetValue<ScreenCaptureResult>("capture");
            if (capture.Source is null)
                throw new InvalidOperationException(Lang.Get("lang.kitopia.the_capture_contains_no_readable_image_data"));

            var regions = await Services.GetRequiredService<PluginCore.IOcrService>()
                .RecognizeAsync(capture.Source, cancellationToken);
            if (!regions.Any(region => !string.IsNullOrWhiteSpace(region.Text)))
                throw new InvalidOperationException(Lang.Get("lang.kitopia.no_text_was_recognized"));

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                Services.GetRequiredService<Ocr.IOcrResultWindow>().Show(capture.Source, regions);
            });
            context.GetValue<Action<string>>("recognizedText")?.Invoke(
                string.Join(Environment.NewLine, regions.Select(region => region.Text)));
        }
    }

    private sealed class FileLocksmithAction(IServiceProvider? services) : BuiltInAction(Definition(
        "kitopia/file-locksmith", "lang.kitopia.file_lock_manager", "lang.kitopia.find_and_end_processes_locking_selected_files",
        "lang.kitopia.files_and_devices", 0xe61c, 200,
        CommonSurfaces | ActionSurface.Explorer,
        new ActionInputDefinition("files", ActionInputType.Files, Multiple: true, RequestIfMissing: true)), services)
    {
        public override async ValueTask ExecuteAsync(ActionContext context, CancellationToken cancellationToken = default)
        {
            var files = GetFiles(context);
            if (files.Count == 0)
                files = await Services.GetRequiredService<IFeatureFilePicker>().PickFilesAsync(
                    Lang.Get("lang.kitopia.messages.choose_files_to_check_for_locks"), true, cancellationToken);
            if (files.Count > 0)
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                    Services.GetRequiredService<IFileLocksmithWindow>().ShowForScope(null, files));
        }
    }

    private sealed class LanFileShareAction(IServiceProvider? services) : BuiltInAction(Definition(
        "kitopia/lan-file-share", "lang.kitopia.lan_sharing", "lang.kitopia.send_files_to_devices_on_the_local_network",
        "lang.kitopia.files_and_devices", 0xe974, 210,
        CommonSurfaces | ActionSurface.Explorer,
        new ActionInputDefinition("files", ActionInputType.Files, Multiple: true, RequestIfMissing: true)), services)
    {
        public override async ValueTask ExecuteAsync(ActionContext context, CancellationToken cancellationToken = default)
        {
            var files = GetFiles(context);
            if (files.Count == 0)
                files = await Services.GetRequiredService<IFeatureFilePicker>().PickFilesAsync(
                    Lang.Get("lang.kitopia.messages.choose_files_to_share"), true, cancellationToken);
            if (files.Count > 0)
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                    Services.GetRequiredService<ILanFileShareWindow>().Show(files));
        }
    }

    private sealed class IndexAddAction(IServiceProvider? services) : BuiltInAction(Definition(
        "kitopia/index-add", "lang.kitopia.add_to_index", "lang.kitopia.manage_the_local_index_and_everything_search",
        "lang.kitopia.files_and_devices", 0xf3ae, 205, ActionSurface.Explorer | ActionSurface.Scenario,
        new ActionInputDefinition("files", ActionInputType.Files, Required: true, Multiple: true)), services)
    {
        public override ValueTask ExecuteAsync(ActionContext context, CancellationToken cancellationToken = default)
        {
            var files = GetFiles(context);
            var search = Services.GetRequiredService<ISearchFeatureService>();
            foreach (var file in files) search.AddToIndex(file);
            return ValueTask.CompletedTask;
        }
    }
}
