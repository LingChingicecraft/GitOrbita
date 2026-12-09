using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GitOrbita.Protocol;
using GitOrbita.Repository.Session;

namespace GitOrbita.Desktop.History;

public sealed record StarGraph(string RepoId, StarNode[] Nodes, StarEdge[] Edges);

/// <summary>
/// 从真实提交历史构建星图数据（骨架版）：
/// 时间越新越靠近中心，角度按黄金角展开，高度由 SHA 决定；边 = 父子关系。
/// </summary>
public static class StarMapBuilder
{

    public static async Task<StarGraph> BuildAsync(
        string? repositoryPath, int maxNodes, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(repositoryPath))
        {
            return new StarGraph("none", Array.Empty<StarNode>(), Array.Empty<StarEdge>());
        }

        var opened = await RepositorySessions.OpenAsync(repositoryPath, ct);
        if (!opened.Succeeded)
        {
            return new StarGraph("error", Array.Empty<StarNode>(), Array.Empty<StarEdge>());
        }

        await using var session = opened.Session!;

        var records = new List<CommitRecord>();
        await foreach (var record in session.ReadCommitsAsync(CommitOrder.TimeDescending, maxNodes, ct))
        {
            records.Add(record);
            ct.ThrowIfCancellationRequested();
        }

        var indexBySha = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < records.Count; i++)
        {
            indexBySha[records[i].Sha] = i;
        }

        // 拓扑布局：lane 决定角度（分支射线），深度决定半径（根在中心、越外越新）。
        var lanes = new List<string?>();
        var laneOf = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var depthOf = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        for (var i = records.Count - 1; i >= 0; i--)
        {
            var record = records[i];
            var depth = 0;
            foreach (var parent in record.Parents)
            {
                if (depthOf.TryGetValue(parent, out var parentDepth))
                {
                    depth = Math.Max(depth, parentDepth + 1);
                }
            }

            depthOf[record.Sha] = depth;
        }

        foreach (var record in records)
        {
            var lane = lanes.FindIndex(
                s => s is not null && string.Equals(s, record.Sha, StringComparison.OrdinalIgnoreCase));
            if (lane < 0)
            {
                lane = lanes.IndexOf(null);
                if (lane < 0)
                {
                    lanes.Add(null);
                    lane = lanes.Count - 1;
                }
            }

            laneOf[record.Sha] = lane;

            var firstParent = record.Parents.FirstOrDefault(
                p => indexBySha.ContainsKey(p));
            lanes[lane] = firstParent;

            for (var p = 1; p < record.Parents.Count; p++)
            {
                var parent = record.Parents[p];
                if (indexBySha.ContainsKey(parent) &&
                    !lanes.Any(x => string.Equals(x, parent, StringComparison.OrdinalIgnoreCase)))
                {
                    lanes.Insert(lane + 1, parent);
                }
            }

            if (firstParent is not null &&
                lanes.Count(x => string.Equals(x, firstParent, StringComparison.OrdinalIgnoreCase)) > 1)
            {
                lanes[lane] = null;
            }

            while (lanes.Count > 0 && lanes[^1] is null)
            {
                lanes.RemoveAt(lanes.Count - 1);
            }
        }

        var maxLanes = Math.Max(1, laneOf.Values.Max() + 1);
        var maxDepth = Math.Max(1, depthOf.Values.DefaultIfEmpty(0).Max());
        var nodes = new StarNode[records.Count];
        var edges = new List<StarEdge>(records.Count * 2);

        for (var i = 0; i < records.Count; i++)
        {
            var record = records[i];
            var lane = laneOf[record.Sha];
            var depth = depthOf[record.Sha];
            var angle = (lane / (double)maxLanes * Math.PI * 2) +
                        ((Hash01(record.Sha + ":a") - 0.5) * 0.06);
            var radius = 0.10 + (0.80 * (depth / (double)maxDepth));

            var x = 0.5 + (Math.Cos(angle) * radius * 0.45);
            var z = 0.5 + (Math.Sin(angle) * radius * 0.45);
            var y = 0.5 + ((Hash01(record.Sha + ":y") - 0.5) * 0.08);

            nodes[i] = new StarNode(
                Sha: record.Sha,
                Index: i,
                X: (float)x,
                Y: (float)y,
                Z: (float)z,
                ColorKey: Math.Abs(HashCode(record.Author.MailAddress ?? record.Author.Name)) % 8,
                Size: 1f,
                ParentCount: record.Parents.Count,
                Message: record.Subject,
                AuthorName: record.Author.Name,
                AuthorEmail: record.Author.MailAddress ?? string.Empty,
                AuthorTime: record.Author.Date.ToString("O"),
                CommitTime: record.Committer.Date.ToString("O"),
                FileCount: 0,
                Additions: 0,
                Deletions: 0);

            foreach (var parent in record.Parents)
            {
                if (indexBySha.TryGetValue(parent, out var parentIndex) && parentIndex != i)
                {
                    edges.Add(new StarEdge(i, parentIndex));
                }
            }
        }

        return new StarGraph(RepoId(repositoryPath), nodes, edges.ToArray());
    }

    private static string RepoId(string repositoryPath)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(repositoryPath.ToLowerInvariant()));
        return Convert.ToHexString(hash)[..12].ToLowerInvariant();
    }

    private static double Hash01(string value)
    {
        if (value.Length >= 8 &&
            uint.TryParse(value[..8], System.Globalization.NumberStyles.HexNumber, null, out var parsed))
        {
            return parsed / (double)uint.MaxValue;
        }

        return (HashCode(value) & 0x7fffffff) / (double)int.MaxValue;
    }

    private static int HashCode(string value)
    {
        var hash = 17;
        foreach (var ch in value)
        {
            hash = unchecked((hash * 31) + ch);
        }

        return hash;
    }
}
