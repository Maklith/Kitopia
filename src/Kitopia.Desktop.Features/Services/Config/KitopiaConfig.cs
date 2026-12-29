using Kitopia.Feature.Localization;
using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia.Controls.Notifications;
using Avalonia.Threading;
using DeviceDiscoverySignature = Kitopia.Feature.DeviceCommunication.Discovery.DeviceDiscoverySignature;
using Kitopia.Desktop.Features.Mcp;
using Kitopia.Desktop.Features.QuickMenu;
using Kitopia.Desktop.Features.Utils;
using Kitopia.Desktop.Features.Services.HotKey;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.Services.Updates;
using Kitopia.Desktop.Features.Ocr;
using Kitopia.Desktop.Features.Translation;
using Kitopia.Desktop.Features.UI.Updates;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.Config;
using PluginCore.CustomScenario.Attribute.ConfigField;
using Serilog;

// ReSharper disable InconsistentNaming
// ReSharper disable FieldCanBeMadeReadOnly.Global

namespace Kitopia.Desktop.Features.Services.Config;

public class HistoryItem
{
    public List<DateTime> AccessTimes { get; set; } = new();
}
public enum ThemeEnum
{
    [System.ComponentModel.Description("lang.kitopia.system_default")]
    跟随系统,
    [System.ComponentModel.Description("lang.kitopia.dark")]
    深色,
    [System.ComponentModel.Description("lang.kitopia.light")]
    浅色
}
[ConfigName("lang.kitopia.kitopia_settings")]
public class KitopiaConfig : ConfigBase
{
    internal const int CurrentSchemaVersion = 6;

    [JsonIgnore]
    public override int CurrentConfigVersion => CurrentSchemaVersion;

    public KitopiaConfig()
    {
        Name = "KitopiaConfig";
    }

    public override void MigrateConfig(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return;

        const int managedCollectionsVersion = 1;
        const int previewScopeVersion = 2;
        const int selectionTranslationHotkeyVersion = 3;
        const int smallOcrVersion = 4;
        const int fullScreenDefaultVersion = 5;
        const int firstRunSetupVersion = 6;

        if (ConfigVersion < smallOcrVersion)
        {
            if (OnnxTargetDevices.Remove("paddleocr-v6-tiny-det", out var detectorDevice))
                OnnxTargetDevices.TryAdd(OcrModelPackage.DetectorSignName, detectorDevice);
            if (OnnxTargetDevices.Remove("paddleocr-v6-tiny-rec", out var recognizerDevice))
                OnnxTargetDevices.TryAdd(OcrModelPackage.RecognizerSignName, recognizerDevice);
        }

        if (ConfigVersion < managedCollectionsVersion)
            MigrateLegacyCollections(root);

        if (ConfigVersion < previewScopeVersion
            && root.TryGetProperty("mouseHotkey", out var previewHotkey)
            && previewHotkey.ValueKind == JsonValueKind.Object
            && !previewHotkey.TryGetProperty(nameof(HotKeyModel.ProcessScope), out _))
        {
            mouseHotkey.ProcessScope = HotKeyProcessScope.Include;
            mouseHotkey.ProcessNames = ["explorer.exe"];
            mouseHotkey.IgnoreTextInput = true;
        }

        if (ConfigVersion < selectionTranslationHotkeyVersion &&
            !root.TryGetProperty(nameof(selectionTranslationAutoHotKey), out _))
        {
            if (root.TryGetProperty("selectionTranslationEnabled", out var enabled) &&
                enabled.ValueKind is JsonValueKind.True or JsonValueKind.False)
                selectionTranslationAutoHotKey.IsEnabled = enabled.GetBoolean();

            if (root.TryGetProperty("selectionTranslationExcludedProcesses", out var excluded) &&
                excluded.ValueKind == JsonValueKind.Array)
            {
                selectionTranslationAutoHotKey.ProcessNames = excluded.EnumerateArray()
                    .Where(value => value.ValueKind == JsonValueKind.String)
                    .Select(value => HotKeyModel.NormalizeProcessName(value.GetString()!))
                    .Where(name => name.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                if (selectionTranslationAutoHotKey.ProcessNames.Length > 0)
                    selectionTranslationAutoHotKey.ProcessScope = HotKeyProcessScope.Exclude;
            }
        }

        if (ConfigVersion < fullScreenDefaultVersion)
        {
            if (!HasExplicitHotKeyProperty(root, nameof(searchHotKey), nameof(HotKeyModel.AllowInFullScreen)))
                searchHotKey.AllowInFullScreen = false;
            if (!HasExplicitHotKeyProperty(root, nameof(selectionTranslationAutoHotKey), nameof(HotKeyModel.AllowInFullScreen)))
                selectionTranslationAutoHotKey.AllowInFullScreen = false;
        }

        if (ConfigVersion < firstRunSetupVersion
            && !root.TryGetProperty(nameof(hasCompletedFirstRunSetup), out _))
        {
            hasCompletedFirstRunSetup = true;
        }
    }

    private static bool HasExplicitHotKeyProperty(JsonElement root, string hotKeyField, string propertyName) =>
        root.TryGetProperty(hotKeyField, out var hotKeyElement)
        && hotKeyElement.ValueKind == JsonValueKind.Object
        && hotKeyElement.TryGetProperty(propertyName, out _);

    private void MigrateLegacyCollections(JsonElement root)
    {
        if (!root.TryGetProperty("customCollections", out var legacy)
            || legacy.ValueKind != JsonValueKind.Array)
            return;

        foreach (var value in legacy.EnumerateArray())
        {
            if (value.ValueKind != JsonValueKind.String || value.GetString() is not { } path)
                continue;

            var target = Directory.Exists(path)
                ? managedIndexDirectories
                : managedIndexFiles;
            if (!target.Contains(path, StringComparer.OrdinalIgnoreCase))
                target.Add(path);
        }
    }

    private static ILogger Logger = LogManager.Logger.ForContext<KitopiaConfig>();
    internal static readonly IReadOnlyList<string> DefaultTransientDirectoryNames =
    [
        "temp", "tmp", "temporary", "cache", "caches", "inetcache", "temporary internet files",
        ".minecraft", "assets", "data", "tdata", "logs","node_modules","Emoji","Thumb","PackageCache"
    ];
    internal static readonly IReadOnlyList<string> DefaultAllowedFileExtensions =
    [
        ".md", ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx",
        ".jpg", ".jpeg", ".png", ".bmp", ".webp", ".gif"
    ];

    public List<string> alwayShows = new();
    public string userToken = string.Empty;

    public bool mcpEnabled;
    public int mcpPort = 30513;
    public Dictionary<string, McpPermission> mcpPermissions = new(StringComparer.Ordinal);

    // Keep the local bearer secret out of serialized settings, backups and exports.
    private Lazy<string> _mcpToken = new(() => LoadMcpToken(false));
    [JsonIgnore] internal string McpToken => _mcpToken.Value;

    internal void RegenerateMcpToken() => _mcpToken = new Lazy<string>(LoadMcpToken(true));

    private static string LoadMcpToken(bool regenerate)
    {
        var path = Path.Combine(KitopiaPaths.AppRoot, ".mcp-token");
        if (!regenerate && File.Exists(path))
        {
            var saved = File.ReadAllText(path);
            if (saved.Length == 64 && saved.All(char.IsAsciiHexDigit)) return saved;
        }

        var token = RandomNumberGenerator.GetHexString(64);
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try
        {
            using (var writer = new StreamWriter(temporary, options)) writer.Write(token);
            File.Move(temporary, path, overwrite: true);
            return token;
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    public Dictionary<string, string> OnnxTargetDevices = new();
    public Dictionary<string, string> deviceCustomNames = new();

    public string devicePersistentId = string.Empty;
    public string devicePrivateKey = string.Empty;

    public bool EnsureDeviceIdentity()
    {
        devicePersistentId = devicePersistentId?.Trim() ?? string.Empty;
        devicePrivateKey = devicePrivateKey?.Trim() ?? string.Empty;

        var changed = false;

        if (!DeviceDiscoverySignature.TryDerivePublicKey(devicePrivateKey, out var publicKey))
        {
            var keyPair = DeviceDiscoverySignature.CreateKeyPair();
            devicePrivateKey = keyPair.PrivateKey;
            publicKey = keyPair.PublicKey;
            changed = true;
        }

        if (!string.Equals(devicePersistentId, publicKey, StringComparison.Ordinal))
        {
            devicePersistentId = publicKey;
            changed = true;
        }

        return changed;
    }

    [ConfigFieldCategory("lang.kitopia.general", 0xF6AA)]
    [ConfigField<ThemeEnum>("lang.kitopia.theme", "lang.kitopia.system_default_dark_or_light", 0xF33C)]
    public ThemeEnum themeChoice = ThemeEnum.跟随系统;

    // Empty means follow the operating system's UI language.
    public string language = string.Empty;

    public bool hasCompletedFirstRunSetup = false;

    [ConfigField("lang.kitopia.use_system_accent_color", "lang.kitopia.use_the_accent_color_from_windows_personalization", 0xF2F6, ConfigFieldType.布尔)]
    public bool followSystemAccentColor = false;

    [ConfigField("lang.kitopia.accent_color", "", 0xF593, ConfigFieldType.颜色,
        VisibleWhen = nameof(followSystemAccentColor), VisibleWhenValue = false)]
    public string accentColor = "#0064FA";

    [ConfigField("lang.kitopia.start_automatically", "lang.kitopia.may_be_blocked_by_antivirus_software", 0xF678, ConfigFieldType.布尔)]
    public bool autoStart = true;

    [ConfigField("lang.kitopia.prefer_early_startup", "lang.kitopia.prefer_early_startup_description", 0xF678,
        ConfigFieldType.布尔, VisibleWhen = nameof(autoStart))]
    public bool preferEarlyStartup = false;

    [ConfigField("lang.kitopia.allow_clipboard_access", "lang.kitopia.required_for_reading_clipboard_paths_and_saving_clipboard_images", 0xF2CA, ConfigFieldType.布尔)]
    public bool canReadClipboard = true;

    internal const int DefaultScenarioIterationQuota = 1_000_000;
    internal const int DefaultScenarioTimeoutSeconds = 3600;

    [ConfigFieldCategory("lang.kitopia.scenarios", 0xE065)]
    [ConfigField("lang.kitopia.flow.quota", "lang.kitopia.flow.quota.description", 0xF47F,
        ConfigFieldType.整数, null, int.MaxValue, 1, 1)]
    public int scenarioIterationQuota = DefaultScenarioIterationQuota;

    [ConfigField("lang.kitopia.flow.phaseTimeout", "lang.kitopia.flow.phaseTimeout.description", 0xF191,
        ConfigFieldType.整数, null, 86400, 1, 1)]
    public int scenarioPhaseTimeoutSeconds = DefaultScenarioTimeoutSeconds;

    [ConfigFieldCategory("lang.kitopia.search_window", 0xF690)]
    [ConfigField("lang.kitopia.hide_search_window_border", "lang.kitopia.hide_search_window_border_description", 0xF690, ConfigFieldType.布尔)]
    public bool hideSearchWindowBorder = false;

    [ConfigField("lang.kitopia.vertical_empty_search_results", "lang.kitopia.vertical_empty_search_results_description", 0xF47F, ConfigFieldType.布尔)]
    public bool verticalEmptySearchResults = false;

    [ConfigField("lang.kitopia.search_window_hotkey", "lang.kitopia.hotkey_to_show_the_search_window", 0xF4B9, ConfigFieldType.快捷键, actionName: "searchHotKeyAction")]
    public HotKeyModel searchHotKey = new()
    {
        IsEnabled = true,
        MainName = "Kitopia",
        Name = "显示搜索框",
        IsSelectCtrl = false,
        IsSelectAlt = true,
        IsSelectWin = false,
        IsSelectShift = false,
        SelectKey = EKey.空格,
        AllowInFullScreen = false
    };

    [ConfigField("lang.kitopia.explorer_search", "lang.kitopia.explorer_search_description", 0xF691,
        ConfigFieldType.快捷键, actionName: "explorerSearchHotKeyAction")]
    public HotKeyModel explorerSearchHotKey = new()
    {
        IsEnabled = true,
        MainName = "Kitopia",
        Name = "资源管理器目录搜索",
        SelectKey = EKey.任意键,
        ProcessScope = HotKeyProcessScope.Include,
        ProcessNames = ["explorer"],
        IgnoreTextInput = true
    };

    public Dictionary<string, HistoryItem> lastOpens = new();

    [ConfigField("lang.kitopia.history_limit", "lang.kitopia.maximum_history_entries", 0xF47F, ConfigFieldType.整数列表, null, 10, 1, 1)]
    public int maxHistory = 6;

    [ConfigField("lang.kitopia.use_everything_to_index_documents", "lang.kitopia.required_for_document_indexing", 0xF3AF, ConfigFieldType.布尔)]
    [JsonPropertyName("useEverything")]
    public bool useEverythingForIndexing = true;

    [ConfigField("lang.kitopia.start_everything_automatically", "lang.kitopia.start_everything_if_it_is_not_running", 0xF606, ConfigFieldType.布尔)]
    public bool autoStartEverything = true;

    [ConfigField("lang.kitopia.everything_search_prefix", "lang.kitopia.search_everything_when_the_query_starts_with_this_prefix", 0xF7E0, ConfigFieldType.字符串)]
    [JsonPropertyName("everythingSearchPreString")]
    public string everythingSearchPrefix = "@";

    [ConfigField("lang.kitopia.everything_search_ignore_case", "lang.kitopia.everything_search_ignore_case_description", 0xF7E0, ConfigFieldType.布尔)]
    public bool everythingSearchIgnoreCase = true;


    [ConfigField("lang.kitopia.everything_indexed_file_types", "lang.kitopia.add_matching_files_found_by_everything_to_the_local_index_does_not_limit_live_searches", 0xF4EE, ConfigFieldType.字符串列表支持添加)]
    [JsonPropertyName("everythingSearchExtensions")]
    public ObservableCollection<string> everythingIndexIncludePatterns =
        ["*.docx", "*.doc", "*.xls", "*.xlsx", "*.pdf", "*.ppt", "*.pptx"];

    // Fluent System Icons: F35C developer_board (CPU), F349 data_usage (memory),
    // F191 arrow_sync (refresh interval), F342 data_histogram (overall toggle).
    [ConfigField("lang.kitopia.show_process_usage_in_search", "lang.kitopia.show_process_usage_in_search_description", 0xF342, ConfigFieldType.布尔)]
    public bool showProcessUsageInSearch = true;

    [ConfigField("lang.kitopia.show_process_cpu_usage", "lang.kitopia.show_process_cpu_usage_description", 0xF35C, ConfigFieldType.布尔,
        VisibleWhen = nameof(showProcessUsageInSearch))]
    public bool showProcessCpuUsage = true;

    [ConfigField("lang.kitopia.show_process_memory_usage", "lang.kitopia.show_process_memory_usage_description", 0xF349, ConfigFieldType.布尔,
        VisibleWhen = nameof(showProcessUsageInSearch))]
    public bool showProcessMemoryUsage = true;

    [ConfigField("lang.kitopia.process_usage_refresh_interval", "lang.kitopia.process_usage_refresh_interval_description", 0xF191, ConfigFieldType.整数滑块, null, 5000, 500, 500,
        VisibleWhen = nameof(showProcessUsageInSearch))]
    public int processUsageRefreshMilliseconds = 1000;

    [ConfigFieldCategory("lang.kitopia.semantic_search", 0xF83B)]
    [ConfigField("lang.kitopia.enable_local_semantic_search", "lang.kitopia.use_the_built_in_chinese_semantic_model_and_pinyin_search_to_improve_relevance", 0xF83B,
        ConfigFieldType.布尔)]
    public bool enableSemanticSearch = true;

    [ConfigField("lang.kitopia.semantic_search_delay", "lang.kitopia.delay_after_typing_before_semantic_matching_starts_lower_values_respond_faster", 0xF827,
        ConfigFieldType.整数滑块, null, 1000, 100, 50)]
    public int semanticSearchDebounceMilliseconds = 300;

    [ConfigField("lang.kitopia.semantic_result_limit", "lang.kitopia.maximum_candidates_returned_by_the_local_semantic_index", 0xF57E,
        ConfigFieldType.整数, null, 100, 5, 5)]
    public int semanticSearchMaxResults = 50;

    [ConfigField("lang.kitopia.semantic_text_extensions", "lang.kitopia.extract_and_index_only_these_plain_text_extensions_e_g_md", 0xF4EE, ConfigFieldType.字符串列表支持添加)]
    public ObservableCollection<string> plainTextExtensions = [".md"];

    public List<PluginBaseInfo> EnabledPluginInfos = new()
    {
        new PluginBaseInfo
        {
            Id = 7,
            AuthorName = "Kitopia",
            AuthorId = 1,
            NameSign = "kitopiaex"
        },
        new PluginBaseInfo { NameSign = "kitopiaffmpeg" },
        new PluginBaseInfo { NameSign = "kitopiasemanticsearch" },
        new PluginBaseInfo
        {
            Id = 2,
            AuthorName = "Kitopia",
            AuthorId = 1,
            NameSign = "kitopiaonnxruntimecpu"
        }
    };
    public List<string> errorLnk = new();
    public string everythingOnlyKey = "";

    [ConfigFieldCategory("lang.kitopia.indexing", 0xF3AF)]
    [ConfigField("lang.kitopia.indexing_cpu_limit", "lang.kitopia.limit_logical_processors_used_for_indexing_100_means_unlimited_windows_only", 0xF4C8, ConfigFieldType.整数滑块, null, 100, 5, 5)]
    public int indexingMaximumCpuUsagePercent = 50;

    [ConfigField("lang.kitopia.inference_gpu_memory_limit", "lang.kitopia.inference_gpu_memory_limit_description", 0xF35C, ConfigFieldType.整数, null, 32768, 128, 128)]
    public int inferenceMaximumGpuMemoryMiB = 8192;

    [ConfigField("lang.kitopia.indexed_folders", "lang.kitopia.pre_index_files_in_these_folders_for_local_search", 0xF419, ConfigFieldType.目录列表)]
    public ObservableCollection<string> managedIndexDirectories = new();

    [ConfigField("lang.kitopia.indexed_files", "lang.kitopia.pre_index_these_files_for_local_search", 0xF379, ConfigFieldType.文件列表)]
    public ObservableCollection<string> managedIndexFiles = new();

    [ConfigField("lang.kitopia.allowed_file_extensions", "lang.kitopia.include_these_extensions_when_scanning_folders_does_not_limit_everything_or_manually_added_files_use_pdf_pdf_or_for_all_extensions", 0xF4EE, ConfigFieldType.字符串列表支持添加)]
    public ObservableCollection<string> allowedFileExtensions =
        new(DefaultAllowedFileExtensions);

    [ConfigField("lang.kitopia.excluded_folder_names", "lang.kitopia.skip_paths_containing_these_folder_names_such_as_cache_folders", 0xE65D, ConfigFieldType.字符串列表支持添加)]
    public ObservableCollection<string> transientDirectoryNames =
        new(DefaultTransientDirectoryNames);

    [ConfigField("lang.kitopia.excluded_items", "lang.kitopia.exclude_selected_files_or_folders", 0xE65D, ConfigFieldType.文件和目录列表)]
    public ObservableCollection<string> ignoreItems = new();

    [ConfigFieldCategory("lang.kitopia.selection_translation", 0xF834)]
    [ConfigField<TranslationProvider>("lang.kitopia.translation.provider",
        "lang.kitopia.translation.provider_description", 0xF834)]
    public TranslationProvider translationProvider = TranslationProvider.IndexTranslate;

    [ConfigField("lang.kitopia.selection_translation_auto_hotkey", "lang.kitopia.selection_translation_auto_hotkey_description", 0xE446,
        ConfigFieldType.快捷键, actionName: "selectionTranslationAutoHotKeyAction")]
    public HotKeyModel selectionTranslationAutoHotKey = new()
    {
        IsEnabled = true,
        MainName = "Kitopia",
        Name = "自动划词翻译",
        Type = HotKeyType.Mouse,
        MouseButton = 1,
        MouseTrigger = MouseHotKeyTrigger.DragRelease,
        DragDistancePixels = 4,
        AllowInFullScreen = false
    };

    [ConfigField("lang.kitopia.selection_translation_hotkey", "lang.kitopia.selection_translation_hotkey_description", 0xF4B9,
        ConfigFieldType.快捷键, actionName: "selectionTranslationHotKeyAction")]
    public HotKeyModel selectionTranslationHotKey = new()
    {
        IsEnabled = true,
        MainName = "Kitopia",
        Name = "划词翻译",
        IsSelectCtrl = true,
        IsSelectAlt = true,
        IsSelectShift = false,
        IsSelectWin = false,
        SelectKey = EKey.Y,
        IgnoreTextInput = false
    };

    [ConfigField<TranslationSourceLanguage>("lang.kitopia.selection_translation_source_language",
        "lang.kitopia.selection_translation_source_language_description", 0xF4F4)]
    public TranslationSourceLanguage selectionTranslationSourceLanguage = TranslationSourceLanguage.Auto;

    [ConfigField<TranslationTargetLanguage>("lang.kitopia.selection_translation_target_language",
        "lang.kitopia.selection_translation_target_language_description", 0xF45B)]
    public TranslationTargetLanguage selectionTranslationTargetLanguage = TranslationTargetLanguage.SimplifiedChinese;

    [ConfigFieldCategory("lang.kitopia.file_preview", 0xE5F3)]
    [ConfigField("lang.kitopia.file_preview_hotkey", "lang.kitopia.preview_files_selected_in_explorer_using_a_keyboard_or_mouse_hotkey", 0xE5F3, ConfigFieldType.快捷键, actionName: "mouseHotkeyAction")]
    public HotKeyModel mouseHotkey = new()
    {
        IsEnabled = true,
        MainName = "Kitopia",
        Name = "文件速览",
        IsSelectCtrl = false,
        IsSelectAlt = false,
        Type = HotKeyType.Keyboard,
        ProcessScope = HotKeyProcessScope.Include,
        ProcessNames = ["explorer.exe"],
        IgnoreTextInput = true,
        MouseButton = 1,
        PressTimeMillis = 1500,
        IsSelectWin = false,
        IsSelectShift = false,
        SelectKey = EKey.空格
    };

    public List<string> mouseQuickItems = new();

    [ConfigField("lang.kitopia.skip_archive_extract_prompt", "lang.kitopia.skip_archive_extract_prompt_description", 0xE5F3, ConfigFieldType.布尔)]
    public bool skipArchiveExtractPrompt = false;

    [ConfigFieldCategory("lang.kitopia.screenshot", 0xF255)]
    [ConfigField("lang.kitopia.screenshot_hotkey", "lang.kitopia.edit_screenshot_hotkey", 0xF255, ConfigFieldType.快捷键, actionName: "screenShotHotKeyAction")]
    public HotKeyModel screenShotHotKey = new()
    {
        IsEnabled = true,
        MainName = "Kitopia",
        Name = "截图",
        IsSelectCtrl = true,
        IsSelectAlt = true,
        IsSelectWin = false,
        IsSelectShift = false,
        SelectKey = EKey.Q
    };

    [ConfigField("lang.kitopia.capture_method", "lang.kitopia.try_another_capture_method_if_screenshots_fail", 0xEE5E, ConfigFieldType.自定义选项, actionName: "截图方法列表")]
    public string 截图方法 = "WGC";

    [ConfigField("lang.kitopia.copy_screenshots_directly_to_clipboard", "lang.kitopia.copy_screenshots_without_displaying_the_toolbar", 0xF2CA, ConfigFieldType.布尔)]
    public bool 截图直接复制到剪贴板 = false;

    [ConfigField("lang.kitopia.screenshot_mosaic_blur", "lang.kitopia.higher_values_produce_stronger_blur", 0xF8FB, ConfigFieldType.整数滑块, null, 15, 1, 1)]
    public int GaussianBlurRadius = 6;

    [ConfigField<ScreenRecordingFormat>("lang.kitopia.screen_recording_format", "lang.kitopia.screen_recording_format_description", 0xEEFC)]
    public ScreenRecordingFormat screenRecordingFormat = ScreenRecordingFormat.H264Mp4;

    [ConfigField<ScreenRecordingMode>("lang.kitopia.screen_recording_mode", "lang.kitopia.screen_recording_mode_description", 0xF698)]
    public ScreenRecordingMode screenRecordingMode = ScreenRecordingMode.Region;

    [ConfigField("lang.kitopia.screen_recording_frame_rate", "lang.kitopia.screen_recording_frame_rate_description", 0xF831,
        ConfigFieldType.整数滑块, null, 300, 1, 1)]
    public int screenRecordingFrameRate = 30;

    [ConfigField("lang.kitopia.screen_recording_bitrate", "lang.kitopia.screen_recording_bitrate_description", 0xE9DD,
        ConfigFieldType.整数滑块, null, 200, 1, 1)]
    public int screenRecordingBitrateMbps = 8;

    [ConfigField("lang.kitopia.screen_recording_system_audio", "lang.kitopia.screen_recording_audio_description", 0xEB43, ConfigFieldType.布尔)]
    public bool screenRecordingSystemAudio;

    [ConfigField("lang.kitopia.screen_recording_microphone", "lang.kitopia.screen_recording_audio_description", 0xE7FA, ConfigFieldType.布尔)]
    public bool screenRecordingMicrophone;

    [ConfigField("lang.kitopia.screen_recording_cursor", "lang.kitopia.screen_recording_cursor_description", 0xE444, ConfigFieldType.布尔)]
    public bool screenRecordingIncludeCursor = true;

    [ConfigField("lang.kitopia.screen_recording_file_name", "lang.kitopia.screen_recording_file_name_description", 0xF66A, ConfigFieldType.字符串)]
    public string screenRecordingFileName = "Screen recording";

    [ConfigField("lang.kitopia.screen_recording_output_directory", "lang.kitopia.screen_recording_output_directory_description", 0xF419, ConfigFieldType.目录)]
    public string screenRecordingOutputDirectory = string.Empty;

    [ConfigFieldCategory("lang.kitopia.windows_enhancements", 0xEE5E)]
    [ConfigField("lang.kitopia.always_on_top_hotkey", "lang.kitopia.always_on_top_hotkey", 0xF602, ConfigFieldType.快捷键, actionName: "topMostWindowHotKeyAction")]
    public HotKeyModel topMostWindowHotKey = new()
    {
        IsEnabled = true,
        MainName = "Kitopia",
        Name = "置顶窗口快捷键",
        IsSelectCtrl = true,
        IsSelectAlt = true,
        IsSelectWin = false,
        IsSelectShift = false,
        SelectKey = EKey.T
    };

    [ConfigField("lang.kitopia.capture_mouse_input", "lang.kitopia.required_for_mouse_hotkeys", 0xE444, ConfigFieldType.布尔)]
    public bool mouseCapture = true;

    [ConfigFieldCategory("lang.kitopia.explorer_menu", 0xE9EA)]
    [ConfigField("lang.kitopia.check_companion_installation", "lang.kitopia.the_companion_provides_windows_explorer_context_menu_integration", 0xE9EA, ConfigFieldType.布尔)]
    public bool checkKitopiaCompanion = true;

    [ConfigFieldCategory("lang.kitopia.mouse_quick_menu", 0xF37A)]
    [ConfigField("lang.kitopia.quick_menu.hotkey", "lang.kitopia.quick_menu.hotkey_description", 0xF37A,
        ConfigFieldType.快捷键, actionName: "quickMenuHotKeyAction")]
    public HotKeyModel quickMenuHotKey = new()
    {
        IsEnabled = false,
        MainName = "Kitopia",
        Name = "激活鼠标快捷菜单",
        Type = HotKeyType.Mouse,
        MouseButton = (ushort)MouseHookType.MiddleButton,
        PressTimeMillis = 250,
        ProcessScope = HotKeyProcessScope.Include,
        ProcessNames = ["explorer"],
        AllowInFullScreen = false
    };

    public QuickMenuLayout quickMenuLayout = new();

    [ConfigFieldCategory("lang.kitopia.mouse_quick_menu", 0xF37A)]
    [ConfigField("lang.kitopia.quick_menu.edit", "lang.kitopia.quick_menu.edit_description", 0xF6AA, ConfigFieldType.按钮)]
    public void EditQuickMenu()
    {
        if (ServiceManager.Services?.GetService<IQuickMenuService>() is { } service)
            service.EditLayout();
        else if (ServiceManager.Services?.GetService<PluginCore.Notifications.INotificationService>() is { } notifications)
            _ = notifications.NotifyAsync(Lang.Get("lang.kitopia.mouse_quick_menu"),
                Lang.Get("lang.kitopia.this_feature_is_unavailable_on_this_platform"), PluginCore.Notifications.NotificationSeverity.Warning);
    }

    [ConfigFieldCategory("lang.kitopia.device_sharing", 0xF5EB)]
    [ConfigField("lang.kitopia.device_display_name", "lang.kitopia.leave_empty_to_use_the_computer_name", 0xF4C4, ConfigFieldType.字符串)]
    public string deviceBroadcastName = string.Empty;

    public bool enableBluetoothNearbyDiscovery = false;

    [ConfigField("lang.kitopia.enable_legacy_device_compatibility", "lang.kitopia.enable_legacy_device_compatibility_description", 0xF5EB, ConfigFieldType.布尔)]
    public bool enableLegacyDeviceCompatibility = false;

    [ConfigFieldCategory("lang.kitopia.more", 0xE825)]
    [ConfigField("lang.kitopia.create_shortcuts_on_update", "lang.kitopia.create_desktop_and_start_menu_shortcuts_when_updating", 0xF4EC, ConfigFieldType.布尔)]
    public bool createShortcutsOnUpdate = false;

    [ConfigField("lang.kitopia.allow_silent_updates", "lang.kitopia.allow_silent_updates_description", 0xF191, ConfigFieldType.布尔)]
    public bool allowSilentUpdates = false;

    [ConfigField("lang.kitopia.allow_prerelease_updates", "lang.kitopia.allow_prerelease_updates_description", 0xF1D8, ConfigFieldType.布尔)]
    public bool allowPrereleaseUpdates = false;

    [ConfigFieldCategory("lang.kitopia.more", 0xE825)]
    [ConfigField("lang.kitopia.check_for_updates", "lang.kitopia.check_for_updates_now", 0xF191, ConfigFieldType.按钮, actionName: "检查更新")]
    public async Task CheckUpdate()
    {
        if (ServiceManager.Services?.GetService<IApplicationService>() is { } application)
            await application.CheckUpdate(true);
    }

    [ConfigField("lang.kitopia.view_release_notes", "lang.kitopia.view_release_notes_description", 0xF4C4, ConfigFieldType.按钮)]
    public async Task ViewReleaseNotes()
    {
        var store = ServiceManager.Services?.GetService<ReleaseNotesStore>();
        var notes = store?.GetCurrent(ServiceManager.Version);
#if DEBUG
        var isDebugPreview = false;
        if (notes is null && TryLoadDebugReleaseNotes(ServiceManager.Version) is { } previewNotes)
        {
            notes = previewNotes;
            isDebugPreview = true;
        }
#endif
        if (notes is null)
        {
            if (ServiceManager.Services?.GetService<PluginCore.Notifications.INotificationService>() is { } notifications)
            {
                _ = notifications.NotifyAsync(Lang.Get("lang.kitopia.release_notes"),
                    Lang.Get("lang.kitopia.no_current_release_notes"));
            }

            return;
        }

        var viewModel = new ReleaseNotesDialogViewModel(
            Lang.Get("lang.kitopia.release_notes"),
            notes.Version,
            notes.Markdown,
            originalMarkdown: notes.OriginalMarkdown,
            publishedAt: notes.PublishedAt);
#if DEBUG
        if (isDebugPreview)
        {
            await ReleaseNotesDialog.ShowOnMainWindowAsync(viewModel);
            return;
        }
#endif
        using var translationCts = new CancellationTokenSource();
        _ = viewModel.StartTranslationAsync(
            onTranslated: translated => store!.UpdateCurrentTranslation(notes.Version, translated),
            cancellationToken: translationCts.Token);
        await ReleaseNotesDialog.ShowOnMainWindowAsync(viewModel);
        translationCts.Cancel();
    }

#if DEBUG
    private static StoredReleaseNotes? TryLoadDebugReleaseNotes(string version)
    {
        var normalized = version.TrimStart('v', 'V');
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return null;
        }

        var fileName = $"{normalized}.md";
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "release-notes", fileName);
            if (File.Exists(candidate))
            {
                return new StoredReleaseNotes(normalized, File.ReadAllText(candidate), PublishedAt: DateTimeOffset.Now);
            }
        }

        return null;
    }
#endif

#if DEBUG
    [ConfigFieldCategory("lang.kitopia.settings.developer", 0xE207)]
    [ConfigField("lang.kitopia.settings.local_server", "lang.kitopia.settings.local_server_description", 0xE207, ConfigFieldType.布尔)]
    public bool useLocalhostDebug = false;
#endif

    public override void BeforeLoad()
    {
        invokes.Add("screenShotHotKeyAction", new Action<HotKeyModel>(e =>
        {
            Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var services = ServiceManager.Services;
                    if (services?.GetService<IServiceProviderIsService>()?.IsService(typeof(IScreenCaptureManager)) == true)
                        services.GetService<IScreenCaptureWindow>()?.CaptureScreen();
                })
                .GetTask()
                .ContinueWith((e) =>
                {
                    if (e.IsFaulted)
                    {
                        Logger.Error(e.Exception, "");
                        var notifications = ServiceManager.Services?.GetService<PluginCore.Notifications.INotificationService>();
                        if (notifications is not null)
                        {
                            _ = notifications.NotifyAsync(Lang.Get("lang.kitopia.screenshot_failed"), e.Exception.Message + e.Exception.StackTrace,
                                PluginCore.Notifications.NotificationSeverity.Error);
                        }
                    }
                });
        }));
        invokes.Add("mouseHotkeyAction", new Action<HotKeyModel>(e =>
        {
            ServiceManager.Services?.GetService<IMouseQuickWindowService>()?.Open();
        }));
        invokes.Add("quickMenuHotKeyAction", new Action<HotKeyModel>(trigger =>
        {
            ServiceManager.Services?.GetService<IQuickMenuService>()?.Toggle(trigger);
        }));
        invokes.Add("selectionTranslationHotKeyAction", new Action<HotKeyModel>(e =>
        {
            _ = ServiceManager.Services?.GetService<ISelectionTranslationService>()?.TriggerManualAsync();
        }));
        invokes.Add("selectionTranslationAutoHotKeyAction", new Action<HotKeyModel>(e =>
        {
            _ = ServiceManager.Services?.GetService<ISelectionTranslationService>()?.TriggerAutomaticAsync(e);
        }));
        invokes.Add("searchHotKeyAction", new Action<HotKeyModel>(e =>
        {
            ServiceManager.Services?.GetService<ISearchWindowService>()?.ShowOrHiddenSearchWindow();
        }));
        invokes.Add("explorerSearchHotKeyAction", new Action<HotKeyModel>(e =>
        {
            ServiceManager.Services?.GetService<ISearchWindowService>()?.ShowExplorerSearch(e);
        }));
        invokes.Add("topMostWindowHotKeyAction", new Action<HotKeyModel>(e =>
        {
            ServiceManager.Services?.GetService<IWindowTool>()?.SelectAndSetWindowTopMost();
        }));
        invokes.Add("截图方法列表",
            new Func<IEnumerable<string>>(() =>
                ServiceManager.Services?.GetService<IScreenCaptureManager>()?.GetCaptureMethodName() ?? []));
    }
}
