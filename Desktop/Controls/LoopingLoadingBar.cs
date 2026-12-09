using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace GitOrbita.Desktop.Controls;

/// <summary>
/// A looping loading bar: the track stays fixed and a bright segment sweeps
/// across it repeatedly. Unlike an indeterminate ProgressBar, it never grows
/// in length; the cycle is a constant loop until the caller hides it.
/// </summary>
public sealed class LoopingLoadingBar : Control
{
    private static readonly Color ElectricBlue = Color.Parse("#3FA9FF");
    private static readonly Color TrackColor = Color.Parse("#14243D");

    private readonly DispatcherTimer timer;
    private double phase;

    public LoopingLoadingBar()
    {
        this.timer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(30),
        };
        this.timer.Tick += (_, _) =>
        {
            this.phase += 0.0286;
            if (this.phase >= 1)
            {
                this.phase -= 1;
            }

            this.InvalidateVisual();
        };
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        this.timer.Start();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        this.timer.Stop();
        base.OnDetachedFromVisualTree(e);
    }

    public override void Render(DrawingContext context)
    {
        var width = this.Bounds.Width;
        var height = this.Bounds.Height;
        if (width <= 0 || height <= 0)
        {
            return;
        }

        var radius = height / 2;
        context.DrawRectangle(
            new SolidColorBrush(TrackColor),
            null,
            new Rect(0, 0, width, height),
            radius,
            radius);

        var segmentWidth = Math.Max(18, width * 0.42);
        var x = this.phase * (width + segmentWidth) - segmentWidth;
        var left = Math.Max(0, x);
        var right = Math.Min(width, x + segmentWidth);
        if (right <= left)
        {
            return;
        }

        var segmentRect = new Rect(left, 0, right - left, height);
        var segmentRadius = Math.Min(radius, segmentRect.Width / 2);
        context.DrawRectangle(
            new SolidColorBrush(ElectricBlue),
            null,
            segmentRect,
            segmentRadius,
            segmentRadius);
    }
}
