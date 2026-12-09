using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace GitOrbita.Desktop.Controls;

/// <summary>
/// A small circular loading indicator. Unlike an indeterminate ProgressBar,
/// it does not grow in length: one dot at a time lights up and fades in a loop.
/// </summary>
public sealed class LoadingSpinner : Control
{
    private const int DotCount = 8;
    private static readonly Color ElectricBlue = Color.Parse("#3FA9FF");

    private readonly DispatcherTimer timer;
    private int phase;

    public LoadingSpinner()
    {
        this.timer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(90),
        };
        this.timer.Tick += (_, _) =>
        {
            this.phase = (this.phase + 1) % DotCount;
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

        var center = new Point(width / 2, height / 2);
        var radius = Math.Max(2, Math.Min(width, height) / 2 - 2);
        var dotRadius = Math.Max(1.8, radius / 3.8);

        for (var i = 0; i < DotCount; i++)
        {
            var angle = -Math.PI / 2 + i * (2 * Math.PI / DotCount);
            var point = new Point(
                center.X + Math.Cos(angle) * radius,
                center.Y + Math.Sin(angle) * radius);
            var age = (this.phase - i + DotCount) % DotCount;
            var alpha = (byte)(30 + 225 * (DotCount - age) / DotCount);
            var brush = new SolidColorBrush(Color.FromArgb(alpha, ElectricBlue.R, ElectricBlue.G, ElectricBlue.B));
            context.DrawEllipse(brush, null, point, dotRadius, dotRadius);
        }
    }
}
