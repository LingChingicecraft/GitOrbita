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
    private const double GoldenAngle = 2.399963229728653;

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

        var nodes = new StarNode[records.Count];
        var edges = new List<StarEdge>(records.Count * 2);
        var count = Math.Max(1, records.Count);

        for (var i = 0; i < records.Count; i++)
        {
            var record = records[i];
            var t = records.Count <= 1 ? 0 : i / (double)(records.Count - 1);
            var angle = i * GoldenAngle;
            var radius = 0.10 + (0.84 * t);

            var x = 0.5 + (Math.Cos(angle) * radius * 0.42);
            var z = 0.5 + (Math.Sin(angle) * radius * 0.42);
            var y = 0.5 + ((Hash01(record.Sha + ":y") - 0.5) * 0.12);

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
