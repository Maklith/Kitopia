using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using FFmpeg.AutoGen;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.Services.Plugin;
using PluginCore.Media;

namespace Kitopia.Desktop.Windows;

public sealed record ScreenRecordingFormatOption(
    string DisplayName,
    string Container,
    string Extension,
    string Codec,
    AVCodecID VideoCodecId,
    bool SupportsAudio);

public partial class ScreenRecordingSettingsDialog : Window
{
    private readonly IReadOnlyList<ScreenRecordingFormatOption> _formats;
    private string? _outputPath;

    public ScreenRecordingSettingsDialog()
    {
        InitializeComponent();
        _formats = GetAvailableFormats();
        FormatBox.ItemsSource = _formats;
        FormatBox.SelectedItem = _formats.FirstOrDefault(format => format.Codec == "libopenh264") ?? _formats.FirstOrDefault();
        AvailabilityText.IsVisible = _formats.Count == 0;
        AudioOptions.IsVisible = SelectedFormat?.SupportsAudio == true;
        BitrateOptions.IsVisible = SelectedFormat?.Container != "gif";
        UpdateSaveState();
        FormatBox.SelectionChanged += (_, _) => OnFormatChanged();
    }

    public ScreenRecordingFormatOption? SelectedFormat => FormatBox?.SelectedItem as ScreenRecordingFormatOption;

    public static Task<ScreenRecordingSettings?> ShowAsync(Window owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        var dialog = new ScreenRecordingSettingsDialog();
        return dialog.ShowDialog<ScreenRecordingSettings?>(owner);
    }

    private static unsafe IReadOnlyList<ScreenRecordingFormatOption> GetAvailableFormats()
    {
        if (!PluginManager.GetEnablePlugins().TryGetValue("kitopiaffmpeg", out var plugin) ||
            plugin.ServiceProvider?.GetService(typeof(Ffmpeg)) is not Ffmpeg { HasRequiredFiles: true } ffmpeg)
            return [];

        try
        {
            _ = ffmpeg.Version;
            var encoders = new[]
            {
                new ScreenRecordingFormatOption("lang.kitopia.screen_recording_h264_mp4", "mp4", ".mp4", "libopenh264", AVCodecID.AV_CODEC_ID_H264, true),
                new ScreenRecordingFormatOption("lang.kitopia.screen_recording_h265_mp4", "mp4", ".mp4", "libkvazaar", AVCodecID.AV_CODEC_ID_HEVC, true),
                new ScreenRecordingFormatOption("lang.kitopia.screen_recording_vp9_webm", "webm", ".webm", "libvpx-vp9", AVCodecID.AV_CODEC_ID_VP9, true),
                new ScreenRecordingFormatOption("lang.kitopia.screen_recording_av1_webm", "webm", ".webm", "libsvtav1", AVCodecID.AV_CODEC_ID_AV1, true),
                new ScreenRecordingFormatOption("lang.kitopia.screen_recording_gif", "gif", ".gif", "gif", AVCodecID.AV_CODEC_ID_GIF, false)
            };
            return encoders.Where(format => FFmpeg.AutoGen.ffmpeg.avcodec_find_encoder(format.VideoCodecId) != null &&
                                             FFmpeg.AutoGen.ffmpeg.avcodec_find_encoder_by_name(format.Codec) != null).ToArray();
        }
        catch (Exception)
        {
            return [];
        }
    }

    private async void BrowseButton_OnClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var format = SelectedFormat;
        if (format is null) return;
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = Kitopia.Feature.Localization.Lang.Get("lang.kitopia.screen_recording_choose_output"),
            SuggestedFileName = $"Screen recording{format.Extension}",
            DefaultExtension = format.Extension.TrimStart('.'),
            FileTypeChoices =
            [
                new FilePickerFileType(Kitopia.Feature.Localization.Lang.Get(format.DisplayName)) { Patterns = [$"*{format.Extension}"] }
            ]
        });
        _outputPath = file?.Path.LocalPath;
        OutputPathBox.Text = _outputPath;
        UpdateSaveState();
    }

    private void OnFormatChanged()
    {
        var format = SelectedFormat;
        AudioOptions.IsVisible = format?.SupportsAudio == true;
        BitrateOptions.IsVisible = format?.Container != "gif";
        if (_outputPath is not null && format is not null)
        {
            _outputPath = Path.ChangeExtension(_outputPath, format.Extension);
            OutputPathBox.Text = _outputPath;
        }
        if (format?.SupportsAudio != true)
        {
            SystemAudioBox.IsChecked = false;
            MicrophoneBox.IsChecked = false;
        }
        UpdateSaveState();
    }

    private void UpdateSaveState() => SaveButton.IsEnabled = SelectedFormat is not null && !string.IsNullOrWhiteSpace(_outputPath);

    private void SaveButton_OnClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (SelectedFormat is not { } format || string.IsNullOrWhiteSpace(_outputPath)) return;
        var framesPerSecond = (FrameRateBox.SelectedItem as ComboBoxItem)?.Tag is string tag && int.TryParse(tag, out var fps)
            ? fps
            : 30;
        Close(new ScreenRecordingSettings(
            _outputPath,
            format.Container,
            format.Codec,
            framesPerSecond,
            format.SupportsAudio && SystemAudioBox.IsChecked == true,
            format.SupportsAudio && MicrophoneBox.IsChecked == true,
            CursorBox.IsChecked == true,
            (int)Math.Round(BitrateSlider.Value)));
    }

    private void CancelButton_OnClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => Close(null);
}
