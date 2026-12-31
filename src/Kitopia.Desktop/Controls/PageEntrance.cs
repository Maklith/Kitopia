using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Kitopia.Feature.Avalonia;

namespace Kitopia.Desktop.Controls;

// One owner per presenter. Only the active run references its target; no outgoing visual is kept.
internal sealed class PageEntrance(bool horizontal = false)
{
    private Animation? _forward;
    private Animation? _backward;
    private CancellationTokenSource? _running;

    public void Cancel() => _running?.Cancel();

    public async Task PlayAsync(Visual host, bool reverse = false)
    {
        Cancel();
        if (!Motion.IsEnabled || !host.IsAttachedToVisualTree()) return;

        var animation = reverse ? _backward ??= Create(-5) : _forward ??= Create(horizontal ? 5 : 4);
        using var run = new CancellationTokenSource();
        _running = run;
        try
        {
            await animation.RunAsync(host, run.Token);
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested)
        {
        }
        finally
        {
            if (ReferenceEquals(_running, run)) _running = null;
        }
    }

    private Animation Create(double offset)
    {
        var axis = horizontal ? TranslateTransform.XProperty : TranslateTransform.YProperty;
        return new Animation
        {
            Duration = Motion.Enter,
            Easing = new CubicEaseOut(),
            FillMode = FillMode.None,
            Children =
            {
                new KeyFrame
                {
                    Cue = new Cue(0d),
                    Setters = { new Setter(Visual.OpacityProperty, 0.8d), new Setter(axis, offset) }
                },
                new KeyFrame
                {
                    Cue = new Cue(1d),
                    Setters = { new Setter(Visual.OpacityProperty, 1d), new Setter(axis, 0d) }
                }
            }
        };
    }
}
