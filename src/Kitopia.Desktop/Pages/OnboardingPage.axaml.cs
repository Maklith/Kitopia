using System;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Media;
using Kitopia.Desktop.Controls;
using Kitopia.Desktop.Features.ViewModel.Pages;
using Kitopia.Feature.Localization;

namespace Kitopia.Desktop.Pages;

public partial class OnboardingPage : UserControl, IDisposable
{
    private OnboardingPageViewModel? _viewModel;
    private readonly PageEntrance _stepEntrance = new(horizontal: true);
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
            if (_viewModel is not null) _viewModel.StepTransitionRequested += OnStepTransitionRequested;
        }
    }

    private void OnDetachedFromVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        _stepEntrance.Cancel();
        DetachHostWindow();
    }

    private void DetachHostWindow()
    {
        if (_hostWindow is not null)
        {
            if (_viewModel is not null) _viewModel.StepTransitionRequested -= OnStepTransitionRequested;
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
        _stepEntrance.Cancel();
        if (_viewModel is not null && _hostWindow is not null)
            _viewModel.StepTransitionRequested -= OnStepTransitionRequested;

        _viewModel = DataContext as OnboardingPageViewModel;
        if (_viewModel is not null)
        {
            if (_hostWindow is not null) _viewModel.StepTransitionRequested += OnStepTransitionRequested;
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

    private void OnStepTransitionRequested(int fromStep, int toStep) =>
        _ = _stepEntrance.PlayAsync(StepHost, reverse: toStep < fromStep);

    public void Dispose()
    {
        _stepEntrance.Cancel();
        AttachedToVisualTree -= OnAttachedToVisualTree;
        DetachedFromVisualTree -= OnDetachedFromVisualTree;
        DetachHostWindow();
        AccentColorPicker.ColorChanged -= OnAccentColorChanged;
        DataContextChanged -= OnDataContextChanged;
        _viewModel = null;
    }
}
