using System;
using System.Collections.Generic;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using GitOrbita.Desktop.History;
using GitOrbita.Desktop.Theme;

namespace GitOrbita.Desktop.Controls;

// This control used to hold IReadOnlyList<GraphRow> for the whole browse
// window. That list was itself a per-commit object graph, independent of the
// CommitStore it was built from. The D34 flow integration changes the input to
// CommitGraph and asks for rows only while painting the visible viewport:
//
// - MeasureOverride uses CommitGraph.Count for the scroll extent.
// - Render asks CommitGraph.GetRow(i) for first..last, never for all rows.
// - SelectAt asks for one row when the user clicks, and RowSelected still
//   carries a GraphRow so the detail panel code does not need to know about the
//   store. The row is a temporary view; the authoritative commit columns stay
//   in CommitStore.
//
// The control deliberately does not cache lanes or commit strings. CommitGraph
// owns the bounded view cache and GraphProjection owns lane checkpoints, so a
// theme repaint or viewport change does not turn this control into a second
// storage layer. Keeping it stateless beyond selection/graph is what makes the
// lazy-row contract testable.
//
// The lane drawing algorithm below is unchanged: LanesBefore/LanesAfter still
// drive vertical segments and parent curves. Only the ownership of the rows
// changed, which keeps the visual result stable while the storage moves to SoA.
/// <summary>
/// Swimlane graph renderer (git log --graph style): one row per commit, one column per lane.
/// </summary>
public sealed class SwimlaneView : Control
{
    private static Color[] LaneColors = CreateLaneColors();
    private static IBrush[] LaneBrushes = CreateBrushes();
    private static IPen[] LanePens = CreatePens();

    static SwimlaneView()
    {
        ThemeManager.Changed += (_, _) =>
        {
            LaneColors = CreateLaneColors();
            LaneBrushes = CreateBrushes();
            LanePens = CreatePens();
        };
    }

    private static Color[] CreateLaneColors() =>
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
    private static IBrush SubjectBrush => ThemeManager.Brush("TextPrimary");
    private static IBrush ShaBrush => ThemeManager.Brush("Sha");
    private static IBrush MutedBrush => ThemeManager.Brush("TextMuted");
    private static readonly Typeface Mono = new(new FontFamily("Cascadia Mono, Consolas"));

    private static IBrush SelectionBrush => ThemeManager.Brush("Selection");

    private CommitGraph? graph;
    private int maxLanes;
    private int selectedIndex = -1;

    public double RowHeight { get; set; } = 22;

    private int Count => this.graph?.Count ?? 0;

    public double LaneWidth { get; set; } = 14;

    public event EventHandler<GraphRow>? RowSelected;

    /// <summary>
    /// Installs a lazy row source. The control only materializes the visible
    /// rows through CommitGraph.GetRow; it never holds the whole window.
    /// </summary>
    public void SetGraph(CommitGraph newGraph)
    {
        this.graph = newGraph;
        this.maxLanes = newGraph.MaxLanes;
        this.selectedIndex = -1;
        this.InvalidateMeasure();
        this.InvalidateVisual();
    }

    public void SelectIndex(int index)
    {
        this.selectedIndex = index;
        this.InvalidateVisual();
    }

    public void ScrollToIndex(int index)
    {
        if (index < 0 || index >= this.Count)
        {
            return;
        }

        var scrollViewer = this.FindAncestorOfType<ScrollViewer>();
        if (scrollViewer is null)
        {
            return;
        }

        var top = index * this.RowHeight;
        var viewport = scrollViewer.Viewport.Height;
        if (top >= scrollViewer.Offset.Y &&
            top + this.RowHeight <= scrollViewer.Offset.Y + viewport)
        {
            return;
        }

        var target = Math.Max(0, top - (viewport / 2) + (this.RowHeight / 2));
        scrollViewer.Offset = new Vector(scrollViewer.Offset.X, target);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        this.SelectAt(e.GetPosition(this).Y);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);

        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            this.SelectAt(e.GetPosition(this).Y);
        }
    }

    private void SelectAt(double y)
    {
        // The control maps a pointer Y coordinate to a row index, not to a
        // stored GraphRow. This is the same row height math as before; the
        // difference is that only the clicked row is materialized.
        //
        // Clicking above the first row or below the last row clamps to the
        // nearest commit. That behavior is intentionally preserved because the
        // detail panel and keyboard-free mouse navigation rely on it.
        if (this.graph is null || this.graph.Count == 0)
        {
            return;
        }

        // Clamp: clicks above the first row or below the last still select the nearest commit.
        var index = Math.Clamp((int)Math.Floor(y / this.RowHeight), 0, this.graph.Count - 1);
        if (index == this.selectedIndex)
        {
            return;
        }

        this.selectedIndex = index;
        this.InvalidateVisual();
        this.RowSelected?.Invoke(this, this.graph.GetRow(index));
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsInfinity(availableSize.Width) ? 1000 : availableSize.Width;
        return new Size(width, this.Count * this.RowHeight);
    }

    public override void Render(DrawingContext context)
    {
        if (this.graph is null || this.graph.Count == 0)
        {
            return;
        }

        var lanesWidth = Math.Max(1, this.maxLanes) * this.LaneWidth;

        // Only rows intersecting the viewport are requested from CommitGraph.
        // A two-row margin keeps partial rows at the top/bottom painted when
        // the scroll position is between row boundaries.
        //
        // This is the main UI-side memory guard: a million-row graph never
        // becomes a million-row GraphRow list; it is a scroll extent plus a
        // viewport-sized set of temporary views.
        var first = 0;
        var last = this.graph.Count - 1;
        var scroll = this.FindAncestorOfType<ScrollViewer>();
        if (scroll is not null)
        {
            var viewport = scroll.Viewport.Height > 0 ? scroll.Viewport.Height : this.Bounds.Height;
            var offset = scroll.Offset.Y;
            first = Math.Max(0, (int)Math.Floor(offset / this.RowHeight) - 2);
            last = Math.Min(
                this.graph.Count - 1,
                (int)Math.Ceiling((offset + viewport) / this.RowHeight) + 2);
        }

        for (var i = first; i <= last; i++)
        {
            var row = this.graph.GetRow(i);
            var top = i * this.RowHeight;
            var middle = top + (this.RowHeight / 2);

            if (i == this.selectedIndex)
            {
                context.FillRectangle(SelectionBrush, new Rect(0, top, this.Bounds.Width, this.RowHeight));
            }

            // Lanes that continue through this row.
            for (var lane = 0; lane < this.maxLanes; lane++)
            {
                var before = At(row.LanesBefore, lane);
                var after = At(row.LanesAfter, lane);
                if (before is null || after != before)
                {
                    continue;
                }

                var x = (lane * this.LaneWidth) + (this.LaneWidth / 2);
                context.DrawLine(this.Pen(lane), new Point(x, top), new Point(x, top + this.RowHeight));
            }

            // Curves from this commit to its parents on the next row.
            var commitX = (row.Lane * this.LaneWidth) + (this.LaneWidth / 2);
            foreach (var parent in row.Parents)
            {
                var parentLane = IndexOf(row.LanesAfter, parent);
                if (parentLane < 0)
                {
                    continue;
                }

                var parentX = (parentLane * this.LaneWidth) + (this.LaneWidth / 2);
                var geometry = new StreamGeometry();
                using (var gc = geometry.Open())
                {
                    gc.BeginFigure(new Point(commitX, middle), false);
                    gc.CubicBezierTo(
                        new Point(commitX, top + (this.RowHeight * 0.65)),
                        new Point(parentX, top + (this.RowHeight * 0.35)),
                        new Point(parentX, top + this.RowHeight));
                    gc.EndFigure(false);
                }

                context.DrawGeometry(null, this.Pen(parentLane), geometry);
            }

            // Commit dot.
            context.DrawEllipse(this.Brush(row.Lane), null, new Point(commitX, middle), 3.6, 3.6);

            // Texts.
            var shaText = this.Text(row.ShortSha, 12, ShaBrush);
            context.DrawText(shaText, new Point(lanesWidth + 10, top + 3));

            var subjectX = lanesWidth + 72;
            var meta = this.Text(
                $"{row.Author} · {row.Time.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}",
                11,
                MutedBrush);

            // Priority: subject first, then author/time, then only the hash when very narrow.
            // The author column is dropped before the subject is squeezed into it.
            var charWidth12 = CharWidth(12);
            var metaX = this.Bounds.Width - meta.Width - 16;
            var fullSubjectWidth = row.Subject.Length * charWidth12;
            var showMeta = subjectX + fullSubjectWidth + 12 <= metaX;

            var subjectMax = showMeta
                ? metaX - subjectX - 12
                : this.Bounds.Width - subjectX - 12;

            var maxChars = (int)(subjectMax / charWidth12);
            if (maxChars >= 4)
            {
                var subject = row.Subject.Length > maxChars ? row.Subject[..maxChars] + "…" : row.Subject;
                var subjectText = this.Text(subject, 12, SubjectBrush);
                context.DrawText(subjectText, new Point(subjectX, top + 3));
            }

            if (showMeta)
            {
                context.DrawText(meta, new Point(metaX, top + 4));
            }
        }
    }

    private FormattedText Text(string value, double size, IBrush brush) =>
        new(value, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Mono, size, brush);

    private static double CharWidth(double size)
    {
        var key = (int)(size * 10);
        if (CharWidths.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var sample = new FormattedText(
            "0123456789", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Mono, size, SubjectBrush);
        var width = sample.Width / 10.0;
        CharWidths[key] = width;
        return width;
    }

    private static readonly Dictionary<int, double> CharWidths = new();

    private IPen Pen(int lane) => LanePens[Math.Abs(lane) % LanePens.Length];

    private IBrush Brush(int lane) => LaneBrushes[Math.Abs(lane) % LaneBrushes.Length];

    private static string? At(string?[] values, int index) =>
        index < values.Length ? values[index] : null;

    private static int IndexOf(string?[] values, string target)
    {
        for (var i = 0; i < values.Length; i++)
        {
            if (string.Equals(values[i], target, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }

    private static IBrush[] CreateBrushes()
    {
        var brushes = new IBrush[LaneColors.Length];
        for (var i = 0; i < LaneColors.Length; i++)
        {
            brushes[i] = new SolidColorBrush(LaneColors[i]);
        }

        return brushes;
    }

    private static IPen[] CreatePens()
    {
        var pens = new IPen[LaneColors.Length];
        for (var i = 0; i < LaneColors.Length; i++)
        {
            pens[i] = new Pen(new SolidColorBrush(LaneColors[i], 0.75), 1.3);
        }

        return pens;
    }
}
