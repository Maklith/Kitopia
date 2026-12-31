using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Kitopia.Feature.Avalonia;

namespace Kitopia.Desktop.Controls;

// Style.Animations builds keyframe subscriptions even when a class selector is inactive.
// A setter, by contrast, supplies the animation only to the opted-in, visible target.
public sealed class EntryMotion : AvaloniaObject
{
    public static readonly AttachedProperty<Animation?> AnimationProperty =
        AvaloniaProperty.RegisterAttached<EntryMotion, Control, Animation?>("Animation");

    static EntryMotion()
    {
        AnimationProperty.Changed.AddClassHandler<Control>((control, change) =>
        {
            control.AttachedToVisualTree -= OnAttached;
            if (change.NewValue is not Animation animation || !Motion.IsEnabled) return;
            control.AttachedToVisualTree += OnAttached;
            if (control.IsAttachedToVisualTree()) _ = PlayAsync(control, animation);
        });
    }

    public static Animation? GetAnimation(Control target) => target.GetValue(AnimationProperty);
    public static void SetAnimation(Control target, Animation? value) => target.SetValue(AnimationProperty, value);

    private static void OnAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is Control target && GetAnimation(target) is { } animation && Motion.IsEnabled)
            _ = PlayAsync(target, animation);
    }

    private static async Task PlayAsync(Control target, Animation animation)
    {
        using var run = new CancellationTokenSource();
        void Detached(object? sender, VisualTreeAttachmentEventArgs e) => run.Cancel();
        void Changed(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property == AnimationProperty && !ReferenceEquals(e.NewValue, animation)) run.Cancel();
        }
        target.DetachedFromVisualTree += Detached;
        target.PropertyChanged += Changed;
        try
        {
            await animation.RunAsync(target, run.Token);
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested) { }
        finally
        {
            target.DetachedFromVisualTree -= Detached;
            target.PropertyChanged -= Changed;
        }
    }
}
