using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using FFmpeg.AutoGen;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.Services.Plugin;
using Kitopia.Desktop.Features.ViewModel.Pages.plugin;
using Kitopia.Feature.Localization;
using PluginCore;
using PluginCore.Media;
using Serilog;

namespace Kitopia.Desktop.Controls;

public partial class ScreenRecordingToolbarControl : UserControl
{
    private static readonly ScreenRecordingModeOption[] Modes =
    [
        new(ScreenRecordingMode.Region),
        new(ScreenRecordingMode.Window),
        new(ScreenRecordingMode.FullScreen)
    ];

    private static readonly ScreenRecordingFormatOption[] Formats =
    [
        new(ScreenRecordingFormat.H264Mp4, "mp4", "libopenh264"),
        new(ScreenRecordingFormat.H265Mp4, "mp4", "libkvazaar"),
        new(ScreenRecordingFormat.Vp9WebM, "webm", "libvpx-vp9"),
        new(ScreenRecordingFormat.Av1WebM, "webm", "libsvtav1"),
        new(ScreenRecordingFormat.Gif, "gif", "gif")
    ];

    private Window? _owner;
    private bool _choosingOutput;

    public ScreenRecordingToolbarControl()
    {
        InitializeComponent();
        Dependency = new PluginDependencyViewModel("kitopiaffmpeg", "[1.0.0,2.0.0)",
            "lang.kitopia.screen_recording_dependency_description", "Kitopia FFmpeg");
        DataContext = Dependency;
        Dependency.PropertyChanged += OnDependencyPropertyChanged;
        FrameRateSlider.Minimum = ScreenRecordingSettings.MinFramesPerSecond;
        FrameRateSlider.Maximum = ScreenRecordingSettings.MaxFramesPerSecond;
        BitrateSlider.Minimum = ScreenRecordingSettings.MinVideoBitrateMbps;
        BitrateSlider.Maximum = ScreenRecordingSettings.MaxVideoBitrateMbps;
        AttachedToVisualTree += OnAttachedToVisualTree;
    }

    public PluginDependencyViewModel Dependency { get; }
    public event Action<ScreenRecordingSettings>? SettingsConfirmed;
    internal bool IsChoosingOutput => _choosingOutput;

    private void OnAttachedToVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        var owner = TopLevel.GetTopLevel(this) as Window;
        if (ReferenceEquals(owner, _owner)) return;
        if (_owner is not null) _owner.Closed -= OnOwnerClosed;
        _owner = owner;
        if (_owner is not null) _owner.Closed += OnOwnerClosed;
    }

    private void OnOwnerClosed(object? sender, EventArgs e)
    {
        if (_owner is not null) _owner.Closed -= OnOwnerClosed;
        _owner = null;
        Dependency.PropertyChanged -= OnDependencyPropertyChanged;
        Dependency.Dispose();
    }

    private void OnDependencyPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PluginDependencyViewModel.IsAvailable) && Dependency.IsAvailable)
        {
            PopulateRecordingOptions();
        }
    }

    private void RecordingOptions_OnOpened(object? sender, EventArgs e)
    {
        if (_choosingOutput)
        {
            RecordButton.Flyout?.Hide();
            return;
        }


        PopulateRecordingOptions();
    }

    private void PopulateRecordingOptions()
    {
        if (!Dependency.IsAvailable || ConfigManger.Config is not { } config)
            return;

        ModeBox.ItemsSource = Modes;
        ModeBox.SelectedItem = Modes.FirstOrDefault(mode => mode.Mode == config.screenRecordingMode)
                               ?? Modes[0];
        var formats = GetAvailableFormats();
        FormatBox.ItemsSource = formats;
        FormatBox.SelectedItem = formats.FirstOrDefault(format => format.Format == config.screenRecordingFormat)
                                 ?? formats.FirstOrDefault();
        FrameRateSlider.Value = Math.Clamp(config.screenRecordingFrameRate,
            ScreenRecordingSettings.MinFramesPerSecond, ScreenRecordingSettings.MaxFramesPerSecond);
        BitrateSlider.Value = Math.Clamp(config.screenRecordingBitrateMbps,
            ScreenRecordingSettings.MinVideoBitrateMbps, ScreenRecordingSettings.MaxVideoBitrateMbps);
        SystemAudioBox.IsChecked = config.screenRecordingSystemAudio;
        MicrophoneBox.IsChecked = config.screenRecordingMicrophone;
        CursorBox.IsChecked = config.screenRecordingIncludeCursor;
        FileNameBox.Text = config.screenRecordingFileName;
        OutputDirectoryBox.Text = config.screenRecordingOutputDirectory;
        AvailabilityText.IsVisible = formats.Length == 0;
        UpdateFormatOptions();
    }

    private static unsafe ScreenRecordingFormatOption[] GetAvailableFormats()
    {
        if (!PluginManager.GetEnablePlugins().TryGetValue("kitopiaffmpeg", out var plugin) ||
            plugin.ServiceProvider?.GetService(typeof(Ffmpeg)) is not Ffmpeg { HasRequiredFiles: true } ffmpeg)
            return [];

        try
        {
            _ = ffmpeg.Version;
            return Formats.Where(format => FFmpeg.AutoGen.ffmpeg.avcodec_find_encoder_by_name(format.Codec) != null).ToArray();
        }
        catch (Exception exception)
        {
            Log.Warning(exception, "Unable to check the available screen recording encoders");
            return [];
        }
    }

    private void FormatBox_OnSelectionChanged(object? sender, SelectionChangedEventArgs e) => UpdateFormatOptions();

    private void UpdateFormatOptions()
    {
        var isGif = FormatBox.SelectedItem is ScreenRecordingFormatOption { Format: ScreenRecordingFormat.Gif };
        FrameRateSlider.Maximum = isGif ? 100 : ScreenRecordingSettings.MaxFramesPerSecond;
        FrameRateSlider.Value = Math.Min(FrameRateSlider.Value, FrameRateSlider.Maximum);
        AudioOptions.IsVisible = !isGif;
        BitrateOptions.IsVisible = !isGif;
        StartButton.IsEnabled = FormatBox.SelectedItem is not null;
    }

    private async void StartRecordingButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (_choosingOutput || _owner is not { } owner || ConfigManger.Config is not { } config) return;
        if (!Dependency.IsAvailable)
        {
            RecordButton.Flyout?.ShowAt(RecordButton);
            return;
        }

        var formats = GetAvailableFormats();
        var format = formats.FirstOrDefault(item => item.Format == config.screenRecordingFormat)
                     ?? formats.FirstOrDefault();
        if (format is null)
        {
            RecordButton.Flyout?.ShowAt(RecordButton);
            return;
        }

        var frameRate = Math.Clamp(config.screenRecordingFrameRate,
            ScreenRecordingSettings.MinFramesPerSecond,
            format.Format == ScreenRecordingFormat.Gif ? 100 : ScreenRecordingSettings.MaxFramesPerSecond);
        var mode = Modes.FirstOrDefault(item => item.Mode == config.screenRecordingMode)?.Mode
                   ?? ScreenRecordingMode.Region;
        FileNameBox.Text = config.screenRecordingFileName;
        await ChooseOutputAndStartAsync(owner, config, mode, format, frameRate,
            config.screenRecordingBitrateMbps, config.screenRecordingSystemAudio,
            config.screenRecordingMicrophone, config.screenRecordingIncludeCursor);
    }

    private async void StartButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (_choosingOutput || _owner is not { } owner || ConfigManger.Config is not { } config ||
            ModeBox.SelectedItem is not ScreenRecordingModeOption mode ||
            FormatBox.SelectedItem is not ScreenRecordingFormatOption format) return;

        await ChooseOutputAndStartAsync(owner, config, mode.Mode, format, (int)FrameRateSlider.Value,
            (int)BitrateSlider.Value, SystemAudioBox.IsChecked == true,
            MicrophoneBox.IsChecked == true, CursorBox.IsChecked == true);
    }

    private async void BrowseOutputDirectory_OnClick(object? sender, RoutedEventArgs e)
    {
        if (_owner is not { } owner || ConfigManger.Config is not { } config || _choosingOutput) return;
        _choosingOutput = true;
        try
        {
            var currentFolder = Directory.Exists(config.screenRecordingOutputDirectory)
                ? await owner.StorageProvider.TryGetFolderFromPathAsync(config.screenRecordingOutputDirectory)
                : null;
            var folders = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = Lang.Get("lang.kitopia.screen_recording_output_directory"),
                AllowMultiple = false,
                SuggestedStartLocation = currentFolder
            });
            var path = folders.FirstOrDefault()?.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(path) && ReferenceEquals(owner, _owner))
            {
                config.screenRecordingOutputDirectory = path;
                OutputDirectoryBox.Text = path;
                await ConfigManger.SaveAsync(config.Name);
            }
        }
        catch (Exception exception)
        {
            Log.Error(exception, "Unable to choose the screen recording output folder");
        }
        finally
        {
            _choosingOutput = false;
        }
    }

    private async Task ChooseOutputAndStartAsync(Window owner, KitopiaConfig config, ScreenRecordingMode mode,
        ScreenRecordingFormatOption format, int frameRate, int bitrate, bool systemAudio,
        bool microphone, bool includeCursor)
    {
        if (!ReferenceEquals(owner, _owner)) return;
        var directory = Directory.Exists(config.screenRecordingOutputDirectory)
            ? config.screenRecordingOutputDirectory
            : Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        if (string.IsNullOrWhiteSpace(directory)) directory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var fileName = string.IsNullOrWhiteSpace(FileNameBox.Text) ? "Screen recording" : FileNameBox.Text.Trim();
        if (fileName.EndsWith($".{format.Container}", StringComparison.OrdinalIgnoreCase))
            fileName = fileName[..^(format.Container.Length + 1)];
        if (string.IsNullOrWhiteSpace(fileName) || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            RecordButton.Flyout?.ShowAt(RecordButton);
            return;
        }
        var outputPath = GetAvailableOutputPath(directory, fileName, format.Container);
        config.screenRecordingMode = mode;
        config.screenRecordingFormat = format.Format;
        config.screenRecordingFrameRate = frameRate;
        config.screenRecordingBitrateMbps = bitrate;
        config.screenRecordingSystemAudio = systemAudio;
        config.screenRecordingMicrophone = microphone;
        config.screenRecordingIncludeCursor = includeCursor;
        config.screenRecordingFileName = fileName;
        config.screenRecordingOutputDirectory = directory;
        OutputDirectoryBox.Text = directory;
        var supportsAudio = format.Format != ScreenRecordingFormat.Gif;
        SettingsConfirmed?.Invoke(new ScreenRecordingSettings(outputPath, format.Container, format.Codec, frameRate,
            supportsAudio && systemAudio, supportsAudio && microphone, includeCursor, bitrate, mode));
        try { await ConfigManger.SaveAsync(config.Name); }
        catch (Exception) { /* The configuration service reports write failures. */ }
    }

    private static string GetAvailableOutputPath(string directory, string fileName, string extension)
    {
        var path = Path.Combine(directory, $"{fileName}.{extension}");
        for (var index = 1; File.Exists(path) || Directory.Exists(path); index++)
            path = Path.Combine(directory, $"{fileName} ({index}).{extension}");
        return path;
    }
}

internal sealed record ScreenRecordingModeOption(ScreenRecordingMode Mode);

internal sealed record ScreenRecordingFormatOption(ScreenRecordingFormat Format, string Container, string Codec);
