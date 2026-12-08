using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GitOrbita.Repository;
using GitOrbita.Repository.Structures;
using Repo = GitOrbita.Repository.Repository;

namespace GitOrbita.Desktop.History;

public enum DiffKind
{
    Added,
    Modified,
    Deleted,
}

public sealed class DiffEntry
{
    public required string Path { get; init; }

    public required DiffKind Kind { get; init; }

    public required TreeBlobEntry? OldEntry { get; init; }

    public required TreeBlobEntry? NewEntry { get; init; }

    public string Symbol => this.Kind switch
    {
        DiffKind.Added => "A",
        DiffKind.Deleted => "D",
        _ => "M",
    };

    public string Display => $"{this.Symbol}  {this.Path}";
}

/// <summary>
/// First-cut tree diff against the first parent. Holds the repository session so blob
/// entries stay readable; dispose when the selection changes.
/// </summary>
public sealed class DiffResult : IDisposable
{
    private const int MaxFiles = 500;

    private readonly StructuredRepository repository;

    private DiffResult(StructuredRepository repository, IReadOnlyList<DiffEntry> entries)
    {
        this.repository = repository;
        this.Entries = entries;
    }

    public IReadOnlyList<DiffEntry> Entries { get; }

    public void Dispose() => this.repository.Dispose();

    public static async Task<DiffResult> BuildAsync(string repositoryPath, string commitSha, CancellationToken ct)
    {
        var repository = await Repo.Factory.OpenStructureAsync(repositoryPath);

        try
        {
            var commit = await repository.GetCommitAsync(ContentAddress.Parse(commitSha));
            if (commit is null)
            {
                return new DiffResult(repository, Array.Empty<DiffEntry>());
            }

            var newMap = new Dictionary<string, TreeBlobEntry>(StringComparer.Ordinal);
            Flatten(await commit.GetTreeRootAsync(ct), string.Empty, newMap);

            var oldMap = new Dictionary<string, TreeBlobEntry>(StringComparer.Ordinal);
            var parentAddress = commit.Parents.FirstOrDefault();
            if (!parentAddress.Equals(default(ContentAddress)))
            {
                var parent = await repository.GetCommitAsync(parentAddress);
                if (parent is not null)
                {
                    Flatten(await parent.GetTreeRootAsync(ct), string.Empty, oldMap);
                }
            }

            var entries = new List<DiffEntry>();
            foreach (var path in oldMap.Keys.Union(newMap.Keys).OrderBy(p => p, StringComparer.Ordinal))
            {
                oldMap.TryGetValue(path, out var oldEntry);
                newMap.TryGetValue(path, out var newEntry);

                if (oldEntry is not null && newEntry is not null &&
                    oldEntry.ContentAddress.Equals(newEntry.ContentAddress))
                {
                    continue;
                }

                var kind = oldEntry is null
                    ? DiffKind.Added
                    : newEntry is null
                        ? DiffKind.Deleted
                        : DiffKind.Modified;

                entries.Add(new DiffEntry
                {
                    Path = path,
                    Kind = kind,
                    OldEntry = oldEntry,
                    NewEntry = newEntry,
                });

                if (entries.Count >= MaxFiles)
                {
                    break;
                }
            }

            return new DiffResult(repository, entries);
        }
        catch
        {
            repository.Dispose();
            throw;
        }
    }

    private static void Flatten(TreeRoot root, string prefix, Dictionary<string, TreeBlobEntry> map) =>
        FlattenEntries(root.Children, prefix, map);

    private static void FlattenEntries(IEnumerable<TreeEntry> entries, string prefix, Dictionary<string, TreeBlobEntry> map)
    {
        foreach (var child in entries)
        {
            switch (child)
            {
                case TreeBlobEntry blob:
                    map[prefix + blob.Name] = blob;
                    break;
                case TreeDirectoryEntry sub:
                    FlattenEntries(sub.Children, prefix + sub.Name + "/", map);
                    break;
            }
        }
    }
}

public static class DiffBuilder
{
    private const int MaxBlobBytes = 256 * 1024;
    private const int MaxLines = 1200;

    public static async Task<string> BuildTextAsync(DiffEntry entry, CancellationToken ct)
    {
        var (oldText, oldBinary) = await ReadAsync(entry.OldEntry, ct);
        var (newText, newBinary) = await ReadAsync(entry.NewEntry, ct);

        if (oldBinary || newBinary)
        {
            return "（二进制或过大，未显示 diff）";
        }

        var oldLines = SplitLines(oldText);
        var newLines = SplitLines(newText);

        if (oldLines.Length > MaxLines || newLines.Length > MaxLines)
        {
            return $"（文件过大：{oldLines.Length} → {newLines.Length} 行，未生成逐行 diff）";
        }

        var output = new StringBuilder();
        output.Append("--- ").AppendLine(entry.Path);
        output.Append("+++ ").AppendLine(entry.Path);

        foreach (var line in LineDiff(oldLines, newLines))
        {
            output.AppendLine(line);
        }

        return output.ToString();
    }


    private static async Task<(string? Text, bool Binary)> ReadAsync(TreeBlobEntry? entry, CancellationToken ct)
    {
        if (entry is null)
        {
            return (null, false);
        }

        await using var stream = await entry.OpenBlobAsync(ct);
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, ct);

        var bytes = buffer.ToArray();
        if (bytes.Length > MaxBlobBytes || Array.IndexOf(bytes, (byte)0) >= 0)
        {
            return (null, true);
        }

        try
        {
            return (new UTF8Encoding(false, true).GetString(bytes), false);
        }
        catch
        {
            return (null, true);
        }
    }

    private static string[] SplitLines(string? text) =>
        (text ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

    private static IEnumerable<string> LineDiff(string[] oldLines, string[] newLines)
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

        var x = 0;
        var y = 0;
        while (x < n && y < m)
        {
            if (oldLines[x] == newLines[y])
            {
                yield return " " + oldLines[x];
                x++;
                y++;
            }
            else if (lcs[x + 1, y] >= lcs[x, y + 1])
            {
                yield return "-" + oldLines[x];
                x++;
            }
            else
            {
                yield return "+" + newLines[y];
                y++;
            }
        }

        while (x < n)
        {
            yield return "-" + oldLines[x++];
        }

        while (y < m)
        {
            yield return "+" + newLines[y++];
        }
    }
}
