using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Media;
using Avalonia.Styling;
#if WINDOWS
using Windows.UI.ViewManagement;
#endif
using Kitopia.Desktop.Features.ViewModel.Pages;
using Kitopia.Feature.Localization;

namespace Kitopia.Desktop.Pages;

public partial class OnboardingPage : UserControl, IDisposable
{
    private OnboardingPageViewModel? _viewModel;
    private CancellationTokenSource? _stepTransitionCts;
    private Window? _hostWindow;
    private bool _syncingAccentColor;

    public OnboardingPage()
    {
        InitializeComponent();
        LanguageComboBox.ItemTemplate = new FuncDataTemplate<string>((code, _) =>
        {
            var label = new TextBlock();
            if (string.IsNullOrEmpty(code))
                label.Bind(TextBlock.TextProperty, new Binding("[lang.kitopia.system_default]") { Source = Lang.Current });
            else
                label.Text = CultureInfo.GetCultureInfo(code).NativeName;
            return label;
        });
        AccentColorPicker.ColorChanged += OnAccentColorChanged;
        DataContextChanged += OnDataContextChanged;
        AttachedToVisualTree += OnAttachedToVisualTree;
        DetachedFromVisualTree += OnDetachedFromVisualTree;
    }

    private void OnAttachedToVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        DetachHostWindow();
        if (TopLevel.GetTopLevel(this) is Window window)
        {
            _hostWindow = window;
            _hostWindow.Activated += OnHostWindowActivated;
        }
    }

    private void OnDetachedFromVisualTree(object? sender, VisualTreeAttachmentEventArgs e) => DetachHostWindow();

    private void DetachHostWindow()
    {
        if (_hostWindow is not null)
        {
            _hostWindow.Activated -= OnHostWindowActivated;
            _hostWindow = null;
        }
    }

    private void OnHostWindowActivated(object? sender, EventArgs e)
    {
        if (_viewModel is { IsStep3: true })
            _viewModel.RefreshCompanionStatus();
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_viewModel is not null)
            _viewModel.StepTransitionRequested -= OnStepTransitionRequested;

        _viewModel = DataContext as OnboardingPageViewModel;
        if (_viewModel is not null)
        {
            _viewModel.StepTransitionRequested += OnStepTransitionRequested;
            _syncingAccentColor = true;
            try
            {
                AccentColorPicker.Color = Color.TryParse(_viewModel.AccentColor, out var color)
                    ? color
                    : Color.FromRgb(0, 100, 250);
            }
            finally
            {
                _syncingAccentColor = false;
            }
        }
    }

    private void OnAccentColorChanged(object? sender, ColorChangedEventArgs e)
    {
        if (_syncingAccentColor || _viewModel is null) return;
        var value = $"#{e.NewColor.R:X2}{e.NewColor.G:X2}{e.NewColor.B:X2}";
        if (!string.Equals(_viewModel.AccentColor, value, StringComparison.OrdinalIgnoreCase))
            _viewModel.AccentColor = value;
    }

    private void OnStepTransitionRequested(int fromStep, int toStep)
    {
        CancelStepTransition();
#if WINDOWS
        if (!new UISettings().AnimationsEnabled)
            return;
#endif
        var direction = toStep >= fromStep ? 12d : -12d;
        var cts = new CancellationTokenSource();
        _stepTransitionCts = cts;
        _ = RunStepTransitionAsync(direction, cts);
    }

    private async Task RunStepTransitionAsync(double startOffsetX, CancellationTokenSource cts)
    {
        try
        {
            var animation = new Animation
            {
                Duration = TimeSpan.FromMilliseconds(180),
                Easing = new CubicEaseOut(),
                FillMode = FillMode.None,
                Children =
                {
                    new KeyFrame
                    {
                        Cue = new Cue(0d),
                        Setters =
                        {
                            new Setter(OpacityProperty, 0d),
                            new Setter(TranslateTransform.XProperty, startOffsetX)
                        }
                    },
                    new KeyFrame
                    {
                        Cue = new Cue(1d),
                        Setters =
                        {
                            new Setter(OpacityProperty, 1d),
                            new Setter(TranslateTransform.XProperty, 0d)
                        }
                    }
                }
            };
            await animation.RunAsync(StepHost, cts.Token);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (ReferenceEquals(_stepTransitionCts, cts))
                _stepTransitionCts = null;
            cts.Dispose();
        }
    }

    private void CancelStepTransition()
    {
        var cts = _stepTransitionCts;
        _stepTransitionCts = null;
        if (cts is null) return;
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public void Dispose()
    {
        CancelStepTransition();
        AttachedToVisualTree -= OnAttachedToVisualTree;
        DetachedFromVisualTree -= OnDetachedFromVisualTree;
        DetachHostWindow();
        AccentColorPicker.ColorChanged -= OnAccentColorChanged;
        DataContextChanged -= OnDataContextChanged;
        if (_viewModel is not null)
        {
            _viewModel.StepTransitionRequested -= OnStepTransitionRequested;
            _viewModel = null;
        }
    }
}
