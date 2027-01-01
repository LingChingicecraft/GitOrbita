using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GitOrbita.Repository;
using GitOrbita.Repository.Session;

namespace GitOrbita.Desktop.History;

public sealed class GraphRow
{
    public required string Sha { get; init; }

    public required string ShortSha { get; init; }

    public required string Subject { get; init; }

    public required string Body { get; init; }

    public required string Author { get; init; }

    public required string AuthorEmail { get; init; }

    public required string Committer { get; init; }

    public required DateTimeOffset CommitterTime { get; init; }

    public required DateTimeOffset Time { get; init; }

    public required int Lane { get; init; }

    public required string?[] LanesBefore { get; init; }

    public required string?[] LanesAfter { get; init; }

    public required string[] Parents { get; init; }

    public required string[] Refs { get; init; }
}

public sealed class CommitGraph
{
    public required IReadOnlyList<GraphRow> Rows { get; init; }

    public required int MaxLanes { get; init; }

    public required int TotalReachable { get; init; }
}

/// <summary>
/// Builds a swimlane graph (git log --graph style) from the repository via D3 session.
/// Data is bounded (maxRows); the view culls to the visible viewport.
/// </summary>
public static class CommitGraphBuilder
{
    public static async Task<CommitGraph> BuildAsync(
        string repositoryPath,
        int maxRows = SharedLimits.BrowseWindowCommits,
        int collectLimit = SharedLimits.BrowseWindowCommits,
        CancellationToken ct = default)
    {
        var opened = await RepositorySessions.OpenAsync(repositoryPath, ct);
        if (!opened.Succeeded)
        {
            throw new InvalidOperationException(
                $"无法打开仓库：{opened.Error?.Kind}: {opened.Error?.Message}");
        }

        await using var session = opened.Session!;
        var snapshot = await session.ReadSnapshotAsync(ct);
        var refs = BuildRefs(snapshot);

        var nodes = new Dictionary<ContentAddress, NodeInfo>();
        var commits = await CommitCache.ReadAsync(
            repositoryPath, session, snapshot, collectLimit, ct);
        foreach (var record in commits)
        {
            ct.ThrowIfCancellationRequested();
            var sha = ContentAddress.Parse(record.Sha);
            nodes[sha] = new NodeInfo(
                record.Parents.Select(ContentAddress.Parse).ToArray(),
                record.Subject,
                record.Body,
                record.Author.Name,
                record.Author.MailAddress ?? string.Empty,
                record.Committer.Name,
                record.Committer.Date,
                record.Author.Date);
        }

        var order = TopologicalOrder(nodes, maxRows);
        var rows = AssignLanes(nodes, order, refs);
        var maxLanes = rows.Count == 0
            ? 0
            : rows.Max(r => Math.Max(r.LanesBefore.Length, r.LanesAfter.Length));

        return new CommitGraph
        {
            Rows = rows,
            MaxLanes = maxLanes,
            TotalReachable = nodes.Count,
        };
    }

    public static async Task<GraphRow?> LoadRowAsync(
        string repositoryPath, string commitSha, CancellationToken ct)
    {
        var opened = await RepositorySessions.OpenAsync(repositoryPath, ct);
        if (!opened.Succeeded)
        {
            return null;
        }

        await using var session = opened.Session!;
        var record = await session.ReadCommitAsync(commitSha, ct);
        if (record is null)
        {
            return null;
        }

        var snapshot = await session.ReadSnapshotAsync(ct);
        var refs = BuildRefs(snapshot);

        return new GraphRow
        {
            Sha = record.Sha,
            ShortSha = record.Sha[..Math.Min(7, record.Sha.Length)],
            Subject = record.Subject,
            Body = record.Body,
            Author = record.Author.Name,
            AuthorEmail = record.Author.MailAddress ?? string.Empty,
            Committer = record.Committer.Name,
            CommitterTime = record.Committer.Date,
            Time = record.Author.Date,
            Lane = 0,
            LanesBefore = Array.Empty<string?>(),
            LanesAfter = Array.Empty<string?>(),
            Parents = record.Parents.ToArray(),
            Refs = refs.TryGetValue(record.Sha, out var labels) ? labels.ToArray() : Array.Empty<string>(),
        };
    }

    private static Dictionary<string, List<string>> BuildRefs(RepoSnapshot snapshot)
    {
        var refs = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        void Add(string address, string label)
        {
            if (!refs.TryGetValue(address, out var list))
            {
                list = new List<string>();
                refs[address] = list;
            }

            if (!list.Contains(label))
            {
                list.Add(label);
            }
        }

        if (!string.IsNullOrEmpty(snapshot.HeadAddress) && !string.IsNullOrEmpty(snapshot.HeadBranch))
        {
            Add(snapshot.HeadAddress, $"HEAD → {snapshot.HeadBranch}");
        }

        foreach (var branch in snapshot.LocalBranches)
        {
            if (string.Equals(branch.Name, snapshot.HeadBranch, StringComparison.Ordinal))
            {
                continue;
            }

            Add(branch.Address, branch.Name);
        }

        foreach (var branch in snapshot.RemoteBranches)
        {
            if (branch.Name.EndsWith("/HEAD", StringComparison.Ordinal))
            {
                continue;
            }

            Add(branch.Address, "remotes/" + branch.Name);
        }

        foreach (var tag in snapshot.Tags)
        {
            Add(tag.Address, "tag: " + tag.Name);
        }

        return refs;
    }

    private static List<ContentAddress> TopologicalOrder(
        Dictionary<ContentAddress, NodeInfo> nodes, int maxRows)
    {
        var childCount = nodes.Keys.ToDictionary(k => k, _ => 0);
        foreach (var node in nodes.Values)
        {
            foreach (var parent in node.Parents)
            {
                if (childCount.ContainsKey(parent))
                {
                    childCount[parent]++;
                }
            }
        }

        var ready = new PriorityQueue<ContentAddress, long>();
        foreach (var kv in childCount)
        {
            if (kv.Value == 0)
            {
                ready.Enqueue(kv.Key, -nodes[kv.Key].AuthorTime.ToUnixTimeSeconds());
            }
        }

        var order = new List<ContentAddress>();
        while (ready.Count > 0 && order.Count < maxRows)
        {
            var sha = ready.Dequeue();
            order.Add(sha);

            foreach (var parent in nodes[sha].Parents)
            {
                if (!childCount.ContainsKey(parent))
                {
                    continue;
                }

                childCount[parent]--;
                if (childCount[parent] == 0)
                {
                    ready.Enqueue(parent, -nodes[parent].AuthorTime.ToUnixTimeSeconds());
                }
            }
        }

        return order;
    }

    private static List<GraphRow> AssignLanes(
        Dictionary<ContentAddress, NodeInfo> nodes,
        List<ContentAddress> order,
        Dictionary<string, List<string>> refs)
    {
        var rows = new List<GraphRow>(order.Count);
        var lanes = new List<ContentAddress?>();

        foreach (var sha in order)
        {
            var info = nodes[sha];

            var lane = lanes.IndexOf(sha);
            if (lane < 0)
            {
                lane = lanes.IndexOf(null);
                if (lane < 0)
                {
                    lanes.Add(null);
                    lane = lanes.Count - 1;
                }
            }

            var beforePadded = new ContentAddress?[lane + 1];
            Array.Copy(lanes.ToArray(), beforePadded, lane + 1);

            ContentAddress? firstParent = info.Parents
                .Where(p => nodes.ContainsKey(p))
                .Select(p => (ContentAddress?)p)
                .FirstOrDefault();

            lanes[lane] = firstParent;

            for (var i = 1; i < info.Parents.Length; i++)
            {
                var parent = info.Parents[i];
                if (!nodes.ContainsKey(parent) || lanes.Contains(parent))
                {
                    continue;
                }

                lanes.Insert(lane + 1, parent);
            }

            if (firstParent is { } tracked &&
                lanes.Count(v => v is { } x && x.Equals(tracked)) > 1)
            {
                lanes[lane] = null;
            }

            while (lanes.Count > 0 && lanes[^1] is null)
            {
                lanes.RemoveAt(lanes.Count - 1);
            }

            var after = lanes.ToArray();

            rows.Add(new GraphRow
            {
                Sha = sha.ToString(),
                ShortSha = sha.ToString()[..7],
                Subject = info.Subject,
                Body = info.Body,
                Author = info.Author,
                AuthorEmail = info.AuthorEmail,
                Committer = info.Committer,
                CommitterTime = info.CommitterTime,
                Time = info.AuthorTime,
                Lane = lane,
                LanesBefore = beforePadded.Select(v => v?.ToString()).ToArray(),
                LanesAfter = after.Select(v => v?.ToString()).ToArray(),
                Parents = info.Parents.Select(p => p.ToString()).ToArray(),
                Refs = refs.TryGetValue(sha.ToString(), out var labels)
                    ? labels.ToArray()
                    : Array.Empty<string>(),
            });
        }

        var maxLanes = rows.Count == 0
            ? 0
            : rows.Max(r => Math.Max(r.LanesBefore.Length, r.LanesAfter.Length));

        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            rows[i] = new GraphRow
            {
                Sha = row.Sha,
                ShortSha = row.ShortSha,
                Subject = row.Subject,
                Body = row.Body,
                Author = row.Author,
                AuthorEmail = row.AuthorEmail,
                Committer = row.Committer,
                CommitterTime = row.CommitterTime,
                Time = row.Time,
                Lane = row.Lane,
                LanesBefore = Pad(row.LanesBefore, maxLanes),
                LanesAfter = Pad(row.LanesAfter, maxLanes),
                Parents = row.Parents,
                Refs = row.Refs,
            };
        }

        return rows;
    }

    private static string?[] Pad(string?[] values, int length)
    {
        if (values.Length >= length)
        {
            return values;
        }

        var padded = new string?[length];
        Array.Copy(values, padded, values.Length);
        return padded;
    }

    private readonly record struct NodeInfo(
        ContentAddress[] Parents,
        string Subject,
        string Body,
        string Author,
        string AuthorEmail,
        string Committer,
        DateTimeOffset CommitterTime,
        DateTimeOffset AuthorTime);
}
