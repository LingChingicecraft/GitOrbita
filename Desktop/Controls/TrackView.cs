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
/// Metro-style track renderer: one vertical column per branch, time running top (newest)
/// to bottom (oldest), turnouts where branches fork or merge.
/// </summary>
public sealed class TrackView : Control
{
    private const double TrackWidth = 240;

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

    private static readonly IBrush StationTextBrush = new SolidColorBrush(Color.Parse("#CFE3FF"));
    private static readonly IBrush StationSubTextBrush = new SolidColorBrush(Color.Parse("#5E7899"));
    private static readonly IBrush LabelBackBrush = new SolidColorBrush(Color.Parse("#05070C"));
    private static readonly Typeface Mono = new(new FontFamily("Cascadia Mono, Consolas"));

    private TrackDiagram? diagram;
    private TrackStation? selected;
    private TrackStation? hovered;
    private Point hoverPoint;
    private ScrollViewer? scrollViewer;
    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);

    public event EventHandler<TrackStation>? StationSelected;

    public void SetDiagram(TrackDiagram? newDiagram)
    {
        this.diagram = newDiagram;
        this.selected = null;
        this.InvalidateMeasure();
        this.InvalidateVisual();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        this.scrollViewer = this.FindAncestorOfType<ScrollViewer>();
        if (this.scrollViewer is not null)
        {
            this.scrollViewer.ScrollChanged += (_, _) => this.InvalidateVisual();
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (this.diagram is null)
        {
            return new Size(availableSize.Width is double.PositiveInfinity ? 900 : availableSize.Width, 0);
        }

        return new Size(this.diagram.Width, this.diagram.Height);
    }

    public override void Render(DrawingContext context)
    {
        if (this.diagram is null)
        {
            return;
        }

        var scrollY = this.scrollViewer?.Offset.Y ?? 0;

        // Columns (branches) with their stations.
        for (var i = 0; i < this.diagram.Tracks.Count; i++)
        {
            var track = this.diagram.Tracks[i];
            var x = TrackX(i);
            var color = TrackColors[i % TrackColors.Length];

            var stations = this.diagram.Stations
                .Where(s => s.Track == i)
                .OrderBy(s => s.Y)
                .ToArray();

            if (stations.Length > 0)
            {
                // Dashed guides above/below the owned stations so the column is traceable
                // even when its commits are outside the current viewport.
                var guidePen = new Pen(
                    new SolidColorBrush(color, 0.45), 1.2, new DashStyle([3, 4], 0));
                var guideTop = scrollY + 34;
                var guideBottom = this.diagram.Height - 24;

                if (stations[0].Y > guideTop)
                {
                    context.DrawLine(guidePen, new Point(x, guideTop), new Point(x, stations[0].Y - 26));
                }

                if (stations[^1].Y < guideBottom)
                {
                    context.DrawLine(guidePen, new Point(x, stations[^1].Y + 26), new Point(x, guideBottom));
                }

                context.DrawLine(
                    new Pen(new SolidColorBrush(color, 0.55), 2.0),
                    new Point(x, stations[0].Y - 26),
                    new Point(x, stations[^1].Y + 26));
            }

            // Sticky column header.
            context.FillRectangle(LabelBackBrush, new Rect(x - 8, scrollY + 4, 230, 26));
            context.DrawText(
                this.Text($"{i + 1}. {track.Name}", 12, new SolidColorBrush(color)),
                new Point(x, scrollY + 8));
        }

        // Turnouts first, so stations sit on top.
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

            var xOld = TrackX(turnout.FromTrack);
            var xNew = TrackX(turnout.ToTrack);
            var color = TrackColors[turnout.ToTrack % TrackColors.Length];
            var pen = turnout.Solid
                ? new Pen(new SolidColorBrush(color, 0.9), 1.8)
                : new Pen(new SolidColorBrush(color, 0.75), 1.6, new DashStyle([4, 3], 0));

            if (!turnout.Solid)
            {
                // Hint: horizontal dashed link at the branch's oldest owned station, i.e. the
                // row where this line ends and returns to the line it came from.
                context.DrawLine(pen, new Point(xOld, newer.Y), new Point(xNew, newer.Y));
                continue;
            }

            if (Math.Abs(xNew - xOld) < 1)
            {
                context.DrawLine(pen, new Point(xOld, older.Y), new Point(xNew, newer.Y));
                continue;
            }

            // Elbow: horizontal at the older commit's row, then vertical up to the newer station.
            var geometry = new StreamGeometry();
            using (var gc = geometry.Open())
            {
                gc.BeginFigure(new Point(xOld, older.Y), false);
                gc.LineTo(new Point(xNew, older.Y));
                gc.LineTo(new Point(xNew, newer.Y));
                gc.EndFigure(false);
            }

            context.DrawGeometry(null, pen, geometry);
        }

        // Stations.
        for (var i = 0; i < this.diagram.Tracks.Count; i++)
        {
            var x = TrackX(i);
            var color = TrackColors[i % TrackColors.Length];

            foreach (var station in this.diagram.Stations.Where(s => s.Track == i))
            {
                var isSelected = ReferenceEquals(station, this.selected);
                if (ReferenceEquals(station, this.hovered))
                {
                    context.FillRectangle(
                        new SolidColorBrush(Color.Parse("#0F1B30")),
                        new Rect(x - 12, station.Y - 26, 232, 52));
                }

                context.DrawEllipse(
                    new SolidColorBrush(isSelected ? Colors.White : color),
                    new Pen(new SolidColorBrush(Color.Parse("#05070C")), 2),
                    new Point(x, station.Y),
                    5.0,
                    5.0);

                context.DrawText(
                    this.Text(station.ShortSha, 11.5, StationTextBrush),
                    new Point(x + 12, station.Y - 19));

                var subject = station.Subject.Length > 20
                    ? station.Subject[..20] + "…"
                    : station.Subject;
                context.DrawText(
                    this.Text(subject, 10.5, StationSubTextBrush),
                    new Point(x + 12, station.Y + 2));
            }
        }

        // Hover card with the commit summary.
        if (this.hovered is { } hover)
        {
            var cardX = Math.Min(this.hoverPoint.X + 18, Math.Max(0, this.diagram.Width - 360));
            var cardY = Math.Min(this.hoverPoint.Y + 14, Math.Max(0, this.diagram.Height - 108));
            var cardRect = new Rect(cardX, cardY, 340, 96);
            context.FillRectangle(new SolidColorBrush(Color.Parse("#0B1730")), cardRect);
            context.DrawRectangle(
                new Pen(new SolidColorBrush(Color.Parse("#2A5D8F")), 1), cardRect);

            context.DrawText(
                this.Text(hover.ShortSha, 12.5, StationTextBrush),
                new Point(cardX + 12, cardY + 8));

            var subject = hover.Subject.Length > 40
                ? hover.Subject[..40] + "…"
                : hover.Subject;
            context.DrawText(
                this.Text(subject, 13, StationTextBrush),
                new Point(cardX + 12, cardY + 30));

            context.DrawText(
                this.Text(
                    $"{hover.Author} · {hover.Time.ToLocalTime():yyyy-MM-dd HH:mm}",
                    11,
                    StationSubTextBrush),
                new Point(cardX + 12, cardY + 56));
        }
    }

    private static double TrackX(int track) => 30 + (track * TrackWidth);

    private FormattedText Text(string value, double size, IBrush brush) =>
        new(value, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Mono, size, brush);

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);

        if (this.diagram is null)
        {
            return;
        }

        var point = e.GetPosition(this);
        var station = this.FindStation(point);
        if (!ReferenceEquals(station, this.hovered))
        {
            this.hovered = station;
            this.InvalidateVisual();
        }

        this.hoverPoint = point;
        this.Cursor = station is null ? Cursor.Default : HandCursor;
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        this.hovered = null;
        this.Cursor = Cursor.Default;
        this.InvalidateVisual();
    }

    private TrackStation? FindStation(Point point)
    {
        if (this.diagram is null)
        {
            return null;
        }

        foreach (var station in this.diagram.Stations)
        {
            var x = TrackX(station.Track);

            // Whole label row is clickable, but leave gaps between stations (58px apart)
            // and between tracks (240px apart) so empty space is not hoverable.
            var left = x - 12;
            var right = x + 220;
            var top = station.Y - 26;
            var bottom = station.Y + 26;

            if (point.X >= left && point.X <= right && point.Y >= top && point.Y <= bottom)
            {
                return station;
            }
        }

        return null;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);

        var station = this.FindStation(e.GetPosition(this));
        if (station is null)
        {
            return;
        }

        this.selected = station;
        this.InvalidateVisual();
        this.StationSelected?.Invoke(this, station);
    }
}
