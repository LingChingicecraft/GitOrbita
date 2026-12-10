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
using GitOrbita.Desktop.Theme;

namespace GitOrbita.Desktop.Controls;

/// <summary>
/// Metro-style track renderer: one vertical column per branch, time running top (newest)
/// to bottom (oldest), turnouts where branches fork or merge.
/// Columns can be filtered/reordered without changing the branch numbers.
/// </summary>
public sealed class TrackView : Control
{
    private const double TrackWidth = 240;

    private static Color[] TrackColors = CreateTrackColors();

    static TrackView()
    {
        ThemeManager.Changed += (_, _) => TrackColors = CreateTrackColors();
    }

    private static Color[] CreateTrackColors() =>
    [
        ThemeManager.GetColor("Branch1"),
        ThemeManager.GetColor("Branch2"),
        ThemeManager.GetColor("Branch3"),
        ThemeManager.GetColor("Branch4"),
        ThemeManager.GetColor("Branch5"),
        ThemeManager.GetColor("Branch6"),
        ThemeManager.GetColor("Branch7"),
        ThemeManager.GetColor("Branch8"),
    ];

    private static IBrush StationTextBrush => ThemeManager.Brush("TextPrimary");
    private static IBrush StationSubTextBrush => ThemeManager.Brush("TextSubtle");
    private static IBrush LabelBackBrush => ThemeManager.Brush("AppBackground");
    private static IBrush HoverBackBrush => ThemeManager.Brush("SurfaceHover");
    private static IBrush CardBackBrush => ThemeManager.Brush("SurfaceAlt");
    private static IBrush CardBorderBrush => ThemeManager.Brush("BorderStrong");
    private static readonly Typeface Mono = new(new FontFamily("Cascadia Mono, Consolas"));
    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);

    private TrackDiagram? diagram;
    private TrackStation? selected;
    private TrackStation? hovered;
    private Point hoverPoint;
    private ScrollViewer? scrollViewer;

    // Identity numbers stay with the branch; these arrays only control the visual order.
    private int[] visualByModel = Array.Empty<int>();
    private int[] modelByVisual = Array.Empty<int>();
    private IReadOnlyDictionary<int, TrackStation[]> stationsByTrack =
        new Dictionary<int, TrackStation[]>();
    private IReadOnlyDictionary<string, TrackStation> stationBySha =
        new Dictionary<string, TrackStation>(StringComparer.Ordinal);

    public event EventHandler<TrackStation>? StationSelected;

    public void SetDiagram(TrackDiagram? newDiagram)
    {
        this.diagram = newDiagram;
        this.selected = null;
        this.hovered = null;

        if (newDiagram is null)
        {
            this.visualByModel = Array.Empty<int>();
            this.modelByVisual = Array.Empty<int>();
            this.stationsByTrack = new Dictionary<int, TrackStation[]>();
            this.stationBySha = new Dictionary<string, TrackStation>(StringComparer.Ordinal);
        }
        else
        {
            this.visualByModel = Enumerable.Range(0, newDiagram.Tracks.Count).ToArray();
            this.modelByVisual = Enumerable.Range(0, newDiagram.Tracks.Count).ToArray();
            this.stationsByTrack = newDiagram.Stations
                .GroupBy(station => station.Track)
                .ToDictionary(
                    group => group.Key,
                    group => group.OrderBy(station => station.Y).ToArray());
            this.stationBySha = newDiagram.Stations
                .GroupBy(station => station.Sha, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        }

        this.InvalidateMeasure();
        this.InvalidateVisual();
    }

    /// <summary>
    /// Sets which tracks are visible and in what visual order. Values are model track indices.
    /// </summary>
    public void SetTrackOrder(IReadOnlyList<int> modelIndicesInVisualOrder)
    {
        if (this.diagram is null)
        {
            return;
        }

        this.visualByModel = Enumerable.Repeat(-1, this.diagram.Tracks.Count).ToArray();
        this.modelByVisual = modelIndicesInVisualOrder.ToArray();
        for (var visual = 0; visual < this.modelByVisual.Length; visual++)
        {
            var model = this.modelByVisual[visual];
            if (model >= 0 && model < this.visualByModel.Length)
            {
                this.visualByModel[model] = visual;
            }
        }

        this.selected = null;
        this.hovered = null;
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

        var width = 40 + (this.modelByVisual.Length * TrackWidth) + 40;
        return new Size(width, this.diagram.Height);
    }

    public override void Render(DrawingContext context)
    {
        if (this.diagram is null)
        {
            return;
        }

        var scrollY = this.scrollViewer?.Offset.Y ?? 0;
        var viewportHeight = this.scrollViewer?.Viewport.Height ?? this.Bounds.Height;
        var viewTop = scrollY - 96;
        var viewBottom = scrollY + viewportHeight + 96;

        // Columns (branches) with their stations.
        for (var visual = 0; visual < this.modelByVisual.Length; visual++)
        {
            var model = this.modelByVisual[visual];
            var track = this.diagram.Tracks[model];
            var x = TrackX(visual);
            var color = TrackColors[model % TrackColors.Length];

            var stations = this.stationsByTrack.TryGetValue(model, out var byTrack)
                ? byTrack
                : Array.Empty<TrackStation>();

            if (stations.Length > 0)
            {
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

            // Sticky column header: identity number is the model index + 1.
            context.FillRectangle(LabelBackBrush, new Rect(x - 8, scrollY + 4, 200, 26));
            context.DrawText(
                this.Text($"{model + 1}. {track.Name}", 12, new SolidColorBrush(color)),
                new Point(x, scrollY + 8));
        }

        // Turnouts first, so stations sit on top.
        var bySha = this.stationBySha;

        foreach (var turnout in this.diagram.Turnouts)
        {
            if (turnout.FromTrack >= this.visualByModel.Length ||
                turnout.ToTrack >= this.visualByModel.Length)
            {
                continue;
            }

            var vOld = this.visualByModel[turnout.FromTrack];
            var vNew = this.visualByModel[turnout.ToTrack];
            if (vOld < 0 || vNew < 0)
            {
                continue;
            }

            if (!bySha.TryGetValue(turnout.OlderSha, out var older) ||
                !bySha.TryGetValue(turnout.NewerSha, out var newer))
            {
                continue;
            }

            if (Math.Max(older.Y, newer.Y) < viewTop || Math.Min(older.Y, newer.Y) > viewBottom)
            {
                continue;
            }

            var xOld = TrackX(vOld);
            var xNew = TrackX(vNew);
            var color = TrackColors[turnout.ToTrack % TrackColors.Length];
            var pen = turnout.Solid
                ? new Pen(new SolidColorBrush(color, 0.9), 1.8)
                : new Pen(new SolidColorBrush(color, 0.75), 1.6, new DashStyle([4, 3], 0));

            if (!turnout.Solid)
            {
                // Hint: horizontal dashed link at the branch's oldest owned station.
                context.DrawLine(pen, new Point(xOld, newer.Y), new Point(xNew, newer.Y));
                continue;
            }

            if (Math.Abs(xNew - xOld) < 1)
            {
                context.DrawLine(pen, new Point(xOld, older.Y), new Point(xNew, newer.Y));
                continue;
            }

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
        for (var visual = 0; visual < this.modelByVisual.Length; visual++)
        {
            var model = this.modelByVisual[visual];
            var x = TrackX(visual);
            var color = TrackColors[model % TrackColors.Length];

            var stations = this.stationsByTrack.TryGetValue(model, out var byTrack)
                ? byTrack
                : Array.Empty<TrackStation>();
            foreach (var station in stations)
            {
                if (station.Y < viewTop || station.Y > viewBottom)
                {
                    continue;
                }

                var isSelected = ReferenceEquals(station, this.selected);
                if (ReferenceEquals(station, this.hovered))
                {
                    context.FillRectangle(HoverBackBrush, new Rect(x - 12, station.Y - 26, 232, 52));
                }

                context.DrawEllipse(
                    new SolidColorBrush(isSelected ? Colors.White : color),
                    new Pen(ThemeManager.Brush("AppBackground"), 2),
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
            var cardX = Math.Min(this.hoverPoint.X + 18, Math.Max(0, this.Bounds.Width - 360));
            var cardY = Math.Min(this.hoverPoint.Y + 14, Math.Max(0, this.Bounds.Height - 108));
            var cardRect = new Rect(cardX, cardY, 340, 96);
            context.FillRectangle(CardBackBrush, cardRect);
            context.DrawRectangle(new Pen(CardBorderBrush, 1), cardRect);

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

    private static double TrackX(int visual) => 30 + (visual * TrackWidth);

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
            var visual = station.Track < this.visualByModel.Length
                ? this.visualByModel[station.Track]
                : -1;
            if (visual < 0)
            {
                continue;
            }

            var x = TrackX(visual);

            // Whole label row is clickable, with gaps between stations and tracks.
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
