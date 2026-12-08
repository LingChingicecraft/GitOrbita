using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace GitOrbita.Desktop.History;

public enum DiffLineKind
{
    Context,
    Added,
    Removed,
    Hunk,
}

public sealed class DiffLine
{
    public required DiffLineKind Kind { get; init; }

    public int? OldNumber { get; init; }

    public int? NewNumber { get; init; }

    public required string Text { get; init; }

    public int HunkId { get; init; } = -1;
}

public sealed class DiffHunk
{
    public required int Id { get; init; }

    public required int Start { get; init; }

    public required int Count { get; init; }
}

/// <summary>
/// Line-based diff document with line numbers and context folding.
/// </summary>
public sealed class DiffDocument
{
    private const int ContextLines = 3;
    private const int MaxLines = 1200;

    private DiffDocument(IReadOnlyList<DiffLine> lines, IReadOnlyList<DiffHunk> hunks)
    {
        this.Lines = lines;
        this.Hunks = hunks;
    }

    public IReadOnlyList<DiffLine> Lines { get; }

    public IReadOnlyList<DiffHunk> Hunks { get; }

    public static DiffDocument Message(string text) =>
        new(
            [new DiffLine { Kind = DiffLineKind.Context, Text = text }],
            Array.Empty<DiffHunk>());

    public static DiffDocument Create(string? oldText, string? newText)
    {
        var oldLines = SplitLines(oldText);
        var newLines = SplitLines(newText);

        if (oldLines.Length > MaxLines || newLines.Length > MaxLines)
        {
            return Message($"（文件过大：{oldLines.Length} → {newLines.Length} 行，未生成逐行 diff）");
        }

        var lines = Build(oldLines, newLines);
        var hunks = BuildHunks(lines);
        return new DiffDocument(lines, hunks);
    }

    public List<DiffLine> GetVisibleLines(ISet<int> expandedHunks)
    {
        var result = new List<DiffLine>(this.Lines.Count);
        var hunkIndex = 0;
        var i = 0;

        while (i < this.Lines.Count)
        {
            if (hunkIndex < this.Hunks.Count && this.Hunks[hunkIndex].Start == i)
            {
                var hunk = this.Hunks[hunkIndex];
                if (expandedHunks.Contains(hunk.Id))
                {
                    for (var k = 0; k < hunk.Count; k++)
                    {
                        result.Add(this.Lines[i + k]);
                    }
                }
                else
                {
                    result.Add(new DiffLine
                    {
                        Kind = DiffLineKind.Hunk,
                        HunkId = hunk.Id,
                        Text = $"⋯ {hunk.Count} 行未变（点击展开）",
                    });
                }

                i += hunk.Count;
                hunkIndex++;
                continue;
            }

            result.Add(this.Lines[i]);
            i++;
        }

        return result;
    }

    public string ToPlainText()
    {
        var builder = new StringBuilder(this.Lines.Count * 60);
        foreach (var line in this.Lines)
        {
            var prefix = line.Kind switch
            {
                DiffLineKind.Added => "+",
                DiffLineKind.Removed => "-",
                DiffLineKind.Hunk => "@",
                _ => " ",
            };
            builder.Append(prefix).Append(line.Text).Append('\n');
        }

        return builder.ToString();
    }

    private static List<DiffLine> Build(string[] oldLines, string[] newLines)
    {
        var n = oldLines.Length;
        var m = newLines.Length;
        var lcs = new int[n + 1, m + 1];

        for (var i = n - 1; i >= 0; i--)
        {
            for (var j = m - 1; j >= 0; j--)
            {
                lcs[i, j] = oldLines[i] == newLines[j]
                    ? lcs[i + 1, j + 1] + 1
                    : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
            }
        }

        var result = new List<DiffLine>(n + m);
        var x = 0;
        var y = 0;

        while (x < n && y < m)
        {
            if (oldLines[x] == newLines[y])
            {
                result.Add(new DiffLine
                {
                    Kind = DiffLineKind.Context,
                    OldNumber = x + 1,
                    NewNumber = y + 1,
                    Text = oldLines[x],
                });
                x++;
                y++;
            }
            else if (lcs[x + 1, y] >= lcs[x, y + 1])
            {
                result.Add(new DiffLine
                {
                    Kind = DiffLineKind.Removed,
                    OldNumber = x + 1,
                    Text = oldLines[x],
                });
                x++;
            }
            else
            {
                result.Add(new DiffLine
                {
                    Kind = DiffLineKind.Added,
                    NewNumber = y + 1,
                    Text = newLines[y],
                });
                y++;
            }
        }

        while (x < n)
        {
            result.Add(new DiffLine
            {
                Kind = DiffLineKind.Removed,
                OldNumber = x + 1,
                Text = oldLines[x++],
            });
        }

        while (y < m)
        {
            result.Add(new DiffLine
            {
                Kind = DiffLineKind.Added,
                NewNumber = y + 1,
                Text = newLines[y++],
            });
        }

        return result;
    }

    private static List<DiffHunk> BuildHunks(List<DiffLine> lines)
    {
        var hunks = new List<DiffHunk>();
        var i = 0;

        while (i < lines.Count)
        {
            if (lines[i].Kind != DiffLineKind.Context)
            {
                i++;
                continue;
            }

            var start = i;
            while (i < lines.Count && lines[i].Kind == DiffLineKind.Context)
            {
                i++;
            }

            var count = i - start;
            if (count > (ContextLines * 2) + 1)
            {
                hunks.Add(new DiffHunk
                {
                    Id = hunks.Count,
                    Start = start + ContextLines,
                    Count = count - (ContextLines * 2),
                });
            }
        }

        return hunks;
    }

    private static string[] SplitLines(string? text) =>
        (text ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
}
