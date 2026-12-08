using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using GitOrbita.Desktop.History;

namespace GitOrbita.Desktop.Controls;

/// <summary>
/// Metro-style track renderer: one horizontal track per branch, stations for commits,
/// turnouts for forks and merges.
/// </summary>
public sealed class TrackView : Control
{
    private static readonly Color[] TrackColors =
    [
        Color.Parse("#8FD0FF"),
        Color.Parse("#F0C674"),
        Color.Parse("#7EE787"),
        Color.Parse("#FF9B9B"),
        Color.Parse("#C792EA"),
        Color.Parse("#79C0FF"),
        Color.Parse("#FFA657"),
        Color.Parse("#56D364"),
    ];

    private static readonly IBrush TrackLabelBrush = new SolidColorBrush(Color.Parse("#8AA4C8"));
    private static readonly IBrush StationTextBrush = new SolidColorBrush(Color.Parse("#CFE3FF"));
    private static readonly IBrush StationSubTextBrush = new SolidColorBrush(Color.Parse("#5E7899"));
    private static readonly IBrush SelectedBrush = new SolidColorBrush(Color.Parse("#FFFFFF"));
    private static readonly Typeface Mono = new(new FontFamily("Cascadia Mono, Consolas"));

    private TrackDiagram? diagram;
    private TrackStation? selected;
    private ScrollViewer? scrollViewer;

    public double TrackHeight { get; set; } = 180;

    public event EventHandler<TrackStation>? StationSelected;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        this.scrollViewer = this.FindAncestorOfType<ScrollViewer>();
        if (this.scrollViewer is not null)
        {
            this.scrollViewer.ScrollChanged += (_, _) => this.InvalidateVisual();
        }
    }

    public void SetDiagram(TrackDiagram? newDiagram)
    {
        this.diagram = newDiagram;
        this.selected = null;
        this.InvalidateMeasure();
        this.InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (this.diagram is null)
        {
            return new Size(availableSize.Width is double.PositiveInfinity ? 800 : availableSize.Width, 0);
        }

        var height = 60 + (this.diagram.Tracks.Count * this.TrackHeight);
        return new Size(this.diagram.Width, height);
    }

    public override void Render(DrawingContext context)
    {
        if (this.diagram is null)
        {
            return;
        }

        for (var i = 0; i < this.diagram.Tracks.Count; i++)
        {
            var track = this.diagram.Tracks[i];
            var y = this.TrackY(i);
            var color = TrackColors[i % TrackColors.Length];
            var pen = new Pen(new SolidColorBrush(color), 2.2);

            var stations = this.diagram.Stations
                .Where(s => s.Track == i)
                .OrderBy(s => s.X)
                .ToArray();

            // Sticky track label (does not scroll horizontally), with an opaque backing.
            var scrollX = this.scrollViewer?.Offset.X ?? 0;
            context.FillRectangle(
                new SolidColorBrush(Color.Parse("#05070C")),
                new Rect(scrollX, y - 40, 180, 26));
            context.DrawText(
                this.Text($"{i + 1}. {track.Name}", 12, new SolidColorBrush(color)),
                new Point(scrollX + 14, y - 36));

            if (stations.Length == 0)
            {
                continue;
            }

            // Base line through the whole track.
            context.DrawLine(
                new Pen(new SolidColorBrush(color, 0.55), 2.0),
                new Point(stations[0].X - 30, y),
                new Point(stations[^1].X + 30, y));

            foreach (var station in stations)
            {
                var isSelected = ReferenceEquals(station, this.selected);
                context.DrawEllipse(
                    new SolidColorBrush(isSelected ? Colors.White : color),
                    new Pen(new SolidColorBrush(Color.Parse("#05070C")), 2),
                    new Point(station.X, y),
                    5.2,
                    5.2);

                context.DrawText(
                    this.Text(station.ShortSha, 9.5, StationTextBrush),
                    new Point(station.X - 20, y - 26));

                var subject = station.Subject.Length > 12
                    ? station.Subject[..12] + "…"
                    : station.Subject;
                context.DrawText(
                    this.Text(subject, 9, StationSubTextBrush),
                    new Point(station.X - 24, y + 12));
            }
        }

        // Turnouts between tracks.
        var bySha = this.diagram.Stations
            .GroupBy(s => s.Sha, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        foreach (var turnout in this.diagram.Turnouts)
        {
            if (!bySha.TryGetValue(turnout.OlderSha, out var older) ||
                !bySha.TryGetValue(turnout.NewerSha, out var newer))
            {
                continue;
            }

            var yOld = this.TrackY(turnout.FromTrack);
            var yNew = this.TrackY(turnout.ToTrack);
            var color = TrackColors[turnout.ToTrack % TrackColors.Length];
            var pen = new Pen(new SolidColorBrush(color, 0.85), 1.8);

            if (Math.Abs(newer.X - older.X) < 1)
            {
                context.DrawLine(pen, new Point(older.X, yOld), new Point(newer.X, yNew));
                continue;
            }

            var geometry = new StreamGeometry();
            using (var gc = geometry.Open())
            {
                gc.BeginFigure(new Point(older.X, yOld), false);
                var elbow = Math.Min(40, Math.Abs(newer.X - older.X) / 2);
                gc.LineTo(new Point(older.X + elbow, yOld));
                gc.LineTo(new Point(newer.X - elbow, yNew));
                gc.LineTo(new Point(newer.X, yNew));
                gc.EndFigure(false);
            }

            context.DrawGeometry(null, pen, geometry);
        }
    }

    private double TrackY(int track) => 52 + (track * this.TrackHeight);

    private FormattedText Text(string value, double size, IBrush brush) =>
        new(value, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Mono, size, brush);

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);

        if (this.diagram is null)
        {
            return;
        }

        var point = e.GetPosition(this);
        TrackStation? best = null;
        var bestDistance = 18.0;

        foreach (var station in this.diagram.Stations)
        {
            var y = this.TrackY(station.Track);
            var dx = station.X - point.X;
            var dy = y - point.Y;
            var distance = Math.Sqrt((dx * dx) + (dy * dy));
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = station;
            }
        }

        if (best is null)
        {
            return;
        }

        this.selected = best;
        this.InvalidateVisual();
        this.StationSelected?.Invoke(this, best);
    }
}
