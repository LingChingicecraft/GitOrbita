using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using GitOrbita.Desktop.History;

namespace GitOrbita.Desktop.Controls;

/// <summary>
/// Diff renderer: line numbers, syntax-highlighted tokens, foldable context runs.
/// </summary>
public sealed class DiffView : Control
{
    private static readonly IBrush DefaultBrush = new SolidColorBrush(Color.Parse("#CFE3FF"));
    private static readonly IBrush GutterBrush = new SolidColorBrush(Color.Parse("#4E6A8C"));
    private static readonly IBrush KeywordBrush = new SolidColorBrush(Color.Parse("#C792EA"));
    private static readonly IBrush StringBrush = new SolidColorBrush(Color.Parse("#7EE787"));
    private static readonly IBrush CommentBrush = new SolidColorBrush(Color.Parse("#5E7899"));
    private static readonly IBrush NumberBrush = new SolidColorBrush(Color.Parse("#F0C674"));
    private static readonly IBrush AddedBrush = new SolidColorBrush(Color.Parse("#7EE787"));
    private static readonly IBrush RemovedBrush = new SolidColorBrush(Color.Parse("#FF9B9B"));
    private static readonly IBrush AddedBackground = new SolidColorBrush(Color.Parse("#0E2A18"));
    private static readonly IBrush RemovedBackground = new SolidColorBrush(Color.Parse("#2A1212"));
    private static readonly IBrush HunkBackground = new SolidColorBrush(Color.Parse("#101A2B"));
    private static readonly IBrush HunkHoverBackground = new SolidColorBrush(Color.Parse("#1B2A44"));
    private static readonly Typeface Mono = new(new FontFamily("Cascadia Mono, Consolas"));

    private readonly Dictionary<long, FormattedText> cache = new();
    private readonly HashSet<int> expandedHunks = new();

    private DiffDocument? document;
    private List<DiffLine> visible = new();
    private string extension = string.Empty;
    private ScrollViewer? scrollViewer;
    private int hoverIndex = -1;
    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);
    private static readonly Cursor ArrowCursor = new(StandardCursorType.Arrow);

    public double RowHeight { get; set; } = 18;

    public void SetDocument(DiffDocument? newDocument, string path)
    {
        this.document = newDocument;
        this.extension = Path.GetExtension(path).ToLowerInvariant();
        this.expandedHunks.Clear();
        this.cache.Clear();
        this.visible = newDocument?.GetVisibleLines(this.expandedHunks) ?? new List<DiffLine>();
        this.InvalidateMeasure();
        this.InvalidateVisual();
    }

    public string GetPlainText() => this.document?.ToPlainText() ?? string.Empty;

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
        var width = availableSize.Width;
        if (double.IsInfinity(width))
        {
            var longest = this.visible.Count == 0 ? 80 : this.visible.Max(l => l.Text.Length);
            width = (longest * 7.2) + 110;
        }

        return new Size(width, this.visible.Count * this.RowHeight);
    }

    public override void Render(DrawingContext context)
    {
        if (this.visible.Count == 0)
        {
            return;
        }

        var offset = this.scrollViewer?.Offset.Y ?? 0;
        var viewport = this.scrollViewer?.Viewport.Height ?? this.Bounds.Height;
        var first = Math.Max(0, (int)(offset / this.RowHeight) - 1);
        var last = Math.Min(this.visible.Count, (int)((offset + viewport) / this.RowHeight) + 2);

        for (var i = first; i < last; i++)
        {
            var line = this.visible[i];
            var top = i * this.RowHeight;

            if (line.Kind == DiffLineKind.Added)
            {
                context.FillRectangle(AddedBackground, new Rect(0, top, this.Bounds.Width, this.RowHeight));
            }
            else if (line.Kind == DiffLineKind.Removed)
            {
                context.FillRectangle(RemovedBackground, new Rect(0, top, this.Bounds.Width, this.RowHeight));
            }
            else if (line.Kind == DiffLineKind.Hunk)
            {
                context.FillRectangle(HunkBackground, new Rect(0, top, this.Bounds.Width, this.RowHeight));
                if (i == this.hoverIndex)
                {
                    context.FillRectangle(
                        HunkHoverBackground,
                        new Rect(80, top - 2, Math.Max(20, this.Bounds.Width - 84), this.RowHeight + 4));
                }
            }

            this.DrawGutter(context, line, top);

            var prefix = line.Kind switch
            {
                DiffLineKind.Added => "+",
                DiffLineKind.Removed => "-",
                DiffLineKind.Hunk => string.Empty,
                _ => " ",
            };

            if (prefix.Length > 0)
            {
                var prefixBrush = line.Kind switch
                {
                    DiffLineKind.Added => AddedBrush,
                    DiffLineKind.Removed => RemovedBrush,
                    _ => GutterBrush,
                };
                context.DrawText(this.Text(prefix, prefixBrush), new Point(72, top + 2));
            }

            if (line.Kind == DiffLineKind.Hunk)
            {
                context.DrawText(this.Text(line.Text, CommentBrush), new Point(88, top + 2));
                continue;
            }

            var x = 88.0;
            foreach (var token in SyntaxTokenizer.Tokenize(line.Text, this.extension))
            {
                var text = this.Text(token.Text, token.Brush);
                context.DrawText(text, new Point(x, top + 2));
                x += text.Width;
            }
        }
    }

    private void DrawGutter(DrawingContext context, DiffLine line, double top)
    {
        if (line.OldNumber is { } oldNumber)
        {
            var text = this.Text(oldNumber.ToString(CultureInfo.InvariantCulture), GutterBrush);
            context.DrawText(text, new Point(34 - text.Width, top + 2));
        }

        if (line.NewNumber is { } newNumber)
        {
            var text = this.Text(newNumber.ToString(CultureInfo.InvariantCulture), GutterBrush);
            context.DrawText(text, new Point(66 - text.Width, top + 2));
        }
    }

    private FormattedText Text(string value, IBrush brush)
    {
        // Cache by (line, token) is handled by the caller for real workloads; first cut
        // reuses a small per-text cache keyed by content and brush.
        var key = (long)value.GetHashCode() * 397 ^ brush.GetHashCode();
        if (this.cache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var text = new FormattedText(
            value, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Mono, 11.5, brush);
        this.cache[key] = text;
        return text;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);

        var index = (int)(e.GetPosition(this).Y / this.RowHeight);
        if (index != this.hoverIndex)
        {
            this.hoverIndex = index;
            this.InvalidateVisual();
        }

        var isHunk = index >= 0 && index < this.visible.Count &&
                     this.visible[index].Kind == DiffLineKind.Hunk;
        this.Cursor = isHunk ? HandCursor : ArrowCursor;
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        this.hoverIndex = -1;
        this.Cursor = ArrowCursor;
        this.InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);

        var index = (int)(e.GetPosition(this).Y / this.RowHeight);
        if (index < 0 || index >= this.visible.Count)
        {
            return;
        }

        var line = this.visible[index];
        if (line.Kind != DiffLineKind.Hunk || line.HunkId < 0 || this.document is null)
        {
            return;
        }

        if (!this.expandedHunks.Remove(line.HunkId))
        {
            this.expandedHunks.Add(line.HunkId);
        }

        this.visible = this.document.GetVisibleLines(this.expandedHunks);
        this.InvalidateMeasure();
        this.InvalidateVisual();
    }
}

internal sealed class SyntaxToken
{
    public required string Text { get; init; }

    public required IBrush Brush { get; init; }
}

internal static class SyntaxTokenizer
{
    private static readonly HashSet<string> CsKeywords =
    [
        "public", "private", "protected", "internal", "static", "readonly", "sealed", "partial",
        "class", "record", "struct", "interface", "enum", "namespace", "using", "var", "new",
        "void", "async", "await", "return", "if", "else", "for", "foreach", "while", "switch",
        "case", "break", "continue", "throw", "try", "catch", "finally", "get", "set", "init",
        "null", "true", "false", "this", "base", "out", "ref", "in", "is", "as", "required",
    ];

    private static readonly HashSet<string> TsKeywords =
    [
        "const", "let", "var", "function", "return", "if", "else", "for", "while", "class",
        "interface", "type", "import", "export", "from", "new", "async", "await", "true",
        "false", "null", "undefined", "this", "extends", "implements", "public", "private",
        "protected", "readonly", "enum", "namespace", "declare", "as", "default", "typeof",
    ];

    private static readonly HashSet<string> FsKeywords =
    [
        "let", "mutable", "module", "open", "type", "match", "with", "fun", "function", "if",
        "then", "else", "for", "while", "do", "done", "in", "member", "interface", "namespace",
        "true", "false", "rec", "and", "begin", "end",
    ];

    public static List<SyntaxToken> Tokenize(string line, string extension)
    {
        var keywords = extension switch
        {
            ".cs" or ".csx" => CsKeywords,
            ".ts" or ".tsx" or ".js" or ".jsx" or ".mjs" => TsKeywords,
            ".fs" or ".fsx" => FsKeywords,
            _ => null,
        };

        var tokens = new List<SyntaxToken>();
        var i = 0;

        while (i < line.Length)
        {
            var c = line[i];

            if (c is '/' && i + 1 < line.Length && line[i + 1] is '/')
            {
                tokens.Add(new SyntaxToken { Text = line[i..], Brush = CommentBrush });
                break;
            }

            if (keywords is null)
            {
                tokens.Add(new SyntaxToken { Text = line[i..], Brush = DefaultBrush });
                break;
            }

            if (char.IsWhiteSpace(c))
            {
                var start = i;
                while (i < line.Length && char.IsWhiteSpace(line[i]))
                {
                    i++;
                }

                tokens.Add(new SyntaxToken { Text = line[start..i], Brush = DefaultBrush });
                continue;
            }

            if (c is '"' or '\'')
            {
                var start = i;
                i++;
                while (i < line.Length)
                {
                    if (line[i] == '\\' && i + 1 < line.Length)
                    {
                        i += 2;
                        continue;
                    }

                    if (line[i] == c)
                    {
                        i++;
                        break;
                    }

                    i++;
                }

                tokens.Add(new SyntaxToken { Text = line[start..i], Brush = StringBrush });
                continue;
            }

            if (char.IsDigit(c))
            {
                var start = i;
                while (i < line.Length && (char.IsDigit(line[i]) || line[i] is '.' or 'x' or 'f' or 'd'))
                {
                    i++;
                }

                tokens.Add(new SyntaxToken { Text = line[start..i], Brush = NumberBrush });
                continue;
            }

            if (char.IsLetter(c) || c == '_')
            {
                var start = i;
                while (i < line.Length && (char.IsLetterOrDigit(line[i]) || line[i] == '_'))
                {
                    i++;
                }

                var word = line[start..i];
                tokens.Add(new SyntaxToken
                {
                    Text = word,
                    Brush = keywords.Contains(word) ? KeywordBrush : DefaultBrush,
                });
                continue;
            }

            tokens.Add(new SyntaxToken { Text = c.ToString(), Brush = DefaultBrush });
            i++;
        }

        return tokens;
    }

    private static readonly IBrush DefaultBrush = new SolidColorBrush(Color.Parse("#CFE3FF"));
    private static readonly IBrush KeywordBrush = new SolidColorBrush(Color.Parse("#C792EA"));
    private static readonly IBrush StringBrush = new SolidColorBrush(Color.Parse("#7EE787"));
    private static readonly IBrush CommentBrush = new SolidColorBrush(Color.Parse("#5E7899"));
    private static readonly IBrush NumberBrush = new SolidColorBrush(Color.Parse("#F0C674"));
}
