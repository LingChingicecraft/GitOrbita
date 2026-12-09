using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GitOrbita.Repository;
using GitOrbita.Repository.Structures;
using Repo = GitOrbita.Repository.Repository;

namespace GitOrbita.Desktop.History;

public sealed class GraphRow
{
    public required string Sha { get; init; }

    public required string ShortSha { get; init; }

    public required string Subject { get; init; }

    public required string Author { get; init; }

    public required string AuthorEmail { get; init; }

    public required string Body { get; init; }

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
/// Builds a swimlane graph (git log --graph style) from the repository.
/// First cut: bounded node count, no virtualization.
/// </summary>
public static class CommitGraphBuilder
{
    public static async Task<CommitGraph> BuildAsync(
        string repositoryPath,
        int maxRows = 300,
        int collectLimit = 4000)
    {
        using var repository = await Repo.Factory.OpenStructureAsync(repositoryPath);

        var tips = new List<ContentAddress>();
        if (repository.Head is { } head)
        {
            tips.Add(head.Head);
        }

        foreach (var branch in repository.BranchesAll.Values.SelectMany(b => b))
        {
            tips.Add(branch.Head);
        }

        var refs = await BuildRefsAsync(repository);

        var nodes = new Dictionary<ContentAddress, NodeInfo>();
        var seen = new HashSet<ContentAddress>();
        var queue = new Queue<ContentAddress>();
        foreach (var tip in tips.Distinct())
        {
            if (seen.Add(tip))
            {
                queue.Enqueue(tip);
            }
        }

        while (queue.Count > 0 && nodes.Count < collectLimit)
        {
            var sha = queue.Dequeue();
            if (nodes.ContainsKey(sha))
            {
                continue;
            }

            var commit = await repository.GetCommitAsync(sha);
            if (commit is null)
            {
                continue;
            }

            var parents = commit.Parents.ToArray();
            nodes[sha] = new NodeInfo(
                parents,
                commit.Subject,
                commit.Body,
                commit.Author.Name,
                commit.Author.MailAddress ?? string.Empty,
                commit.Committer.Name,
                commit.Committer.Date,
                commit.Author.Date);

            foreach (var parent in parents)
            {
                if (seen.Add(parent))
                {
                    queue.Enqueue(parent);
                }
            }
        }

        var order = TopologicalOrder(nodes, maxRows);
        var rows = AssignLanes(nodes, order, refs);
        var maxLanes = rows.Count == 0 ? 0 : rows.Max(r => Math.Max(r.LanesBefore.Length, r.LanesAfter.Length));

        return new CommitGraph
        {
            Rows = rows,
            MaxLanes = maxLanes,
            TotalReachable = nodes.Count,
        };
    }

    private static List<ContentAddress> TopologicalOrder(Dictionary<ContentAddress, NodeInfo> nodes, int maxRows)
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

    private static List<GraphRow> AssignLanes(Dictionary<ContentAddress, NodeInfo> nodes, List<ContentAddress> order, Dictionary<ContentAddress, List<string>> refs)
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

            var before = lanes.Skip(lane).ToArray();
            var beforePadded = new ContentAddress?[lane + 1];
            Array.Copy(lanes.ToArray(), beforePadded, lane + 1);

            // The current lane continues with the first known parent.
            ContentAddress? firstParent = info.Parents
                .Where(p => nodes.ContainsKey(p))
                .Select(p => (ContentAddress?)p)
                .FirstOrDefault();
            lanes[lane] = firstParent;

            // Extra parents spawn new lanes right after the current one.
            for (var i = 1; i < info.Parents.Length; i++)
            {
                var parent = info.Parents[i];
                if (!nodes.ContainsKey(parent) || lanes.Contains(parent))
                {
                    continue;
                }

                lanes.Insert(lane + 1, parent);
            }

            // First parent already tracked in another lane: this lane merges into it.
            if (firstParent is { } tracked && lanes.Count(v => v is { } x && x.Equals(tracked)) > 1)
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
                Refs = refs.TryGetValue(sha, out var shaRefs) ? shaRefs.ToArray() : Array.Empty<string>(),
            });
        }

        var maxLanes = rows.Count == 0
            ? 0
            : rows.Max(r => Math.Max(r.LanesBefore.Length, r.LanesAfter.Length));

        // Pad every row to maxLanes so the renderer can index lanes directly.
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
    private static async Task<Dictionary<ContentAddress, List<string>>> BuildRefsAsync(
        StructuredRepository repository)
    {
        await Task.CompletedTask;
        var refs = new Dictionary<ContentAddress, List<string>>();
        void AddRef(ContentAddress address, string label)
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

        var headBranch = repository.Head;
        if (headBranch is not null)
        {
            AddRef(headBranch.Head, $"HEAD → {headBranch.Name}");
        }

        foreach (var branch in repository.BranchesAll.Values.SelectMany(b => b))
        {
            if (headBranch is not null && !branch.IsRemote && branch.Name == headBranch.Name)
            {
                continue;
            }

            if (branch.IsRemote && branch.Name.EndsWith("/HEAD", StringComparison.Ordinal))
            {
                continue;
            }

            AddRef(branch.Head, branch.IsRemote ? "remotes/" + branch.Name : branch.Name);
        }

        foreach (var tag in repository.Tags.Values)
        {
            if (tag.Type == ContentKind.Commit)
            {
                AddRef(tag.TargetAddress, "tag: " + tag.Name);
            }
        }

        return refs;
    }

    public static async Task<GraphRow?> LoadRowAsync(string repositoryPath, string commitSha, CancellationToken ct)
    {
        using var repository = await Repo.Factory.OpenStructureAsync(repositoryPath);
        var commit = await repository.GetCommitAsync(ContentAddress.Parse(commitSha));
        if (commit is null)
        {
            return null;
        }

        var refs = await BuildRefsAsync(repository);
        return new GraphRow
        {
            Sha = commitSha,
            ShortSha = commitSha[..7],
            Subject = commit.Subject,
            Body = commit.Body,
            Author = commit.Author.Name,
            AuthorEmail = commit.Author.MailAddress ?? string.Empty,
            Committer = commit.Committer.Name,
            CommitterTime = commit.Committer.Date,
            Time = commit.Author.Date,
            Lane = 0,
            LanesBefore = Array.Empty<string?>(),
            LanesAfter = Array.Empty<string?>(),
            Parents = commit.Parents.Select(p => p.ToString()).ToArray(),
            Refs = refs.TryGetValue(commit.ContentAddress, out var list)
                ? list.ToArray()
                : Array.Empty<string>(),
        };
    }
}