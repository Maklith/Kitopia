using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Threading;
using KitopiaEx.Actions;
using KitopiaEx.BatchRename;
using KitopiaEx.ImageCompression;
using KitopiaEx.CustomScenarioMethods;
using KitopiaEx.CustomScenarioValueSerializer;
using KitopiaEx.INodeInputConnector.ScreenCaptureInfoSelfConnector;
using KitopiaEx.Ocr;
using KitopiaEx.VideoCompression;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.Media;
using PluginCore.Localization;

namespace KitopiaEx;

public class KitopiaEx : IPlugin
{
    public static IServiceProvider? ServiceProvider;
    internal static IServiceProvider RequiredServices => Host.Require(ServiceProvider);
    public static Ffmpeg? Ffmpeg { get; private set; }

    public void OnEnabled(IServiceProvider serviceProvider, Dictionary<string, IServiceProvider> dependencyServiceProviders)
    {
        var typeNames = Host.Require(Kitopia.TypeNames);
        var toolTips = Host.Require(Kitopia.ToolTipConverters);
        var converters = Host.Require(Kitopia.JsonConverters);
        void RegisterType(Type type, string key) => typeNames.TryAdd(
            type.FullName ?? throw new ArgumentException(nameof(type)), key);

        typeNames.TryAdd("System.Windows.Media.Imaging.BitmapSource", "lang.kitopiaex.bitmapsource_image");
        RegisterType(typeof(ScreenCaptureInfoSelfConnector), "lang.kitopiaex.screen_capture_information");
        RegisterType(typeof(ScreenCaptureInfo), "lang.kitopiaex.screen_capture_information");
        RegisterType(typeof(ScreenCaptureResult), "lang.kitopiaex.screen_capture_data");
        RegisterType(typeof(IEnumerable<OcrResult>), "lang.kitopiaex.ocr_result_array");
        RegisterType(typeof(ImagePin.ImagePin), "lang.kitopiaex.pinned_image_window");
        RegisterType(typeof(OcrResultShowWindow), "lang.kitopiaex.ocr_result_window");
        ServiceProvider = serviceProvider;
        OnOptionalDependenciesChanged(dependencyServiceProviders);
        toolTips.TryAdd(typeof(ScreenCaptureInfo), info =>
        {
            var screenCaptureInfo = (ScreenCaptureInfo)info;
            if (screenCaptureInfo is { ScreenCaptureType: ScreenCaptureType.屏幕, ScreenInfo: not null, RequestRect: not null })
                return
                    Lang.Format("lang.kitopiaex.messages.screen_origin_value_value_size_value_x_value", screenCaptureInfo.RequestRect.Value.X, screenCaptureInfo.RequestRect.Value.Y, screenCaptureInfo.RequestRect.Value.Width, screenCaptureInfo.RequestRect.Value.Height);
            if (screenCaptureInfo.ScreenCaptureType == ScreenCaptureType.窗口)
            {
                return
                    Lang.Format("lang.kitopiaex.messages.window_value", screenCaptureInfo.WindowInfo?.Title);
            }
            return
                Lang.Get("lang.kitopiaex.messages.the_capture_information_may_be_invalid");
        });
        toolTips.TryAdd(typeof(ScreenCaptureResult), e =>
        {
            var screenCaptureResult = (ScreenCaptureResult)e;
            var screenCaptureInfo = screenCaptureResult.Info;
            if (screenCaptureInfo is { ScreenCaptureType: ScreenCaptureType.屏幕, ScreenInfo: not null, RequestRect: not null })
                return
                    Lang.Format("lang.kitopiaex.messages.screen_origin_value_value_size_value_x_value", screenCaptureInfo.RequestRect.Value.X, screenCaptureInfo.RequestRect.Value.Y, screenCaptureInfo.RequestRect.Value.Width, screenCaptureInfo.RequestRect.Value.Height);
            if (screenCaptureInfo.ScreenCaptureType == ScreenCaptureType.窗口)
            {
                return
                    Lang.Format("lang.kitopiaex.messages.window_value", screenCaptureInfo.WindowInfo?.Title);
            }
            return
                Lang.Get("lang.kitopiaex.messages.the_capture_information_may_be_invalid");
            
        });
        converters.TryAdd(typeof(ScreenCaptureInfo), new ScreenCaptureInfoCustomScenarioValueSerializer());
        toolTips.TryAdd(typeof(OcrResult[]), value => string.Join("\n",
            ((OcrResult[])value).Take(8).Select(region => $"{region.SPoint} → {region.EPoint}  {region.Text}")));
    }

    public void OnDisabled()
    {
        ServiceProvider = null;
        Ffmpeg = null;
        Dispatcher.UIThread.Invoke(() =>
        {
            ImageCompressionWindow.Current?.Close();
            VideoCompressionWindow.Current?.Close();
            BatchRenameWindow.Current?.Close();
        });
        Kitopia.JsonConverters?.Remove(typeof(ScreenCaptureInfo));
        var toolTips = Kitopia.ToolTipConverters;
        toolTips?.Remove(typeof(ScreenCaptureInfo));
        toolTips?.Remove(typeof(ScreenCaptureResult));
        toolTips?.Remove(typeof(OcrResult[]));
    }

    public void OnOptionalDependenciesChanged(Dictionary<string, IServiceProvider> dependencyServiceProviders)
    {
        var previous = Ffmpeg;
        Ffmpeg = dependencyServiceProviders.TryGetValue("kitopiaffmpeg", out var provider)
            ? provider.GetService<Ffmpeg>() : null;
        BatchRenameWindow.Current?.ViewModel.UpdateFfmpeg(Ffmpeg);
        if (previous != null && Ffmpeg != previous)
        {
            ImageCompressionWindow.Current?.Close();
            VideoCompressionWindow.Current?.Close();
        }
    }

    public static IServiceProvider GetServiceProvider()
    {
        var services = new ServiceCollection();
        services.AddSingleton<KitopiaEx>();
        services.AddSingleton<ImageCompressionAction>();
        services.AddSingleton<VideoCompressionAction>();
        services.AddSingleton<BatchRenameAction>();
        services.AddSingleton<TextTranslateAction>();
        services.AddSingleton<WindowSwitcherAction>();
        services.AddSingleton<ScreenCaptureExs.ImagePin>();
        services.AddSingleton<ScreenCaptureExs.QRCode>();
        services.AddSingleton<ScreenCaptureExs.SaveImageToFile>();
        services.AddSingleton<ScreenCaptureExs.Translate>();
        services.AddSingleton<CustomScenarioMethods.Ocr>();
        services.AddSingleton<OpenCvNodes>();
        services.AddSingleton<AdvancedImageNodes>();
        services.AddSingleton<AdvancedMediaNodes>();
        services.AddSingleton<DesktopInteractionNodes>();
        services.AddSingleton<FileManagementNodes>();
        services.AddSingleton<FileLifecycleNodes>();
        services.AddSingleton<DesktopControlNodes>();
        services.AddSingleton<DialogNodes>();
        services.AddSingleton<SystemNodes>();
        services.AddSingleton<MouseNodes>();
        services.AddSingleton<TextEncodingNodes>();
        services.AddSingleton<MathNodes>();
        services.AddSingleton<WaitDebugNodes>();
        services.AddSingleton<FfmpegNodes>();
        services.AddSingleton<TextNodes>();
        services.AddSingleton<WebNodes>();
        services.AddSingleton<RegexNodes>();
        services.AddSingleton<ListNodes>();
        services.AddSingleton<JsonNodes>();
        services.AddSingleton<LogicNodes>();
        services.AddSingleton<DateTimeNodes>();
        services.AddSingleton<FileNodes>();
        services.AddSingleton<InteractionNodes>();
        services.AddSingleton<WindowNodes>();
        services.AddSingleton<QrCoder>();

        services.AddSingleton<SearchItemScenarioMethod>();
        services.AddTransient<ScreenCaptureInfoSelfConnector>();
        services.AddSingleton<KeyboardSimulation>();
        services.AddSingleton<ScreenCaptureNode>();
        services.AddSingleton<CustomScenarioMethods.Translate>();
        services.AddTransient<Image>();
        services.AddTransient<ImagePin.ImagePin>();
        services.AddTransient<ImagePinScenarioMethod>();
        
        var buildServiceProvider = services.BuildServiceProvider();
        ServiceProvider = buildServiceProvider;
        return buildServiceProvider;
    }
}
