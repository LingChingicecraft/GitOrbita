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
/// 从真实提交历史构建星图数据。
/// 形状：半径 r = a·e^(b·n)（只随提交序号增长），角度 θ = n·7°（纯旋转），z = n·sin θ；
/// 分支从主分支的分叉点继续同一条螺线向外展开，原点包在最里侧。
/// </summary>
public static class StarMapBuilder
{
    // 每个提交固定 +137°（质数），打破 30° 的规则蜘蛛网形状；仍是等角螺线。
    private const double Step = 1.0 * Math.PI / 180.0;
    private const double RadiusMin = 0.08;
    private const double RadiusMax = 0.90;
    private const double HorizontalScale = 0.45;
    private const double VerticalScale = 0.45;

    private readonly record struct SpiralPoint(double Theta, double Radius, double Z, int N);

    public static async Task<StarGraph> BuildAsync(
        string? repositoryPath,
        int maxNodes,
        CancellationToken ct,
        StarMapLayoutParameters layout)
    {
        var step = layout.StepDegrees * Math.PI / 180.0;
        var radiusMin = layout.RadiusMin;
        var radiusMax = layout.RadiusMax;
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
        var snapshot = await session.ReadSnapshotAsync(ct);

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

        var points = new Dictionary<string, SpiralPoint>(StringComparer.OrdinalIgnoreCase);

        // 主分支：HEAD 的第一父链（找不到 HEAD 时退化为最新提交）。
        var mainChain = new List<string>();
        var mainSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cursor = !string.IsNullOrEmpty(snapshot.HeadAddress)
            ? snapshot.HeadAddress
            : records.FirstOrDefault()?.Sha;

        var guard = 0;
        while (!string.IsNullOrEmpty(cursor) &&
               indexBySha.TryGetValue(cursor, out var cursorIndex) &&
               guard++ < maxNodes)
        {
            if (mainSeen.Add(cursor))
            {
                mainChain.Add(cursor);
            }

            var record = records[cursorIndex];
            cursor = record.Parents.FirstOrDefault(p => indexBySha.ContainsKey(p));
        }

        mainChain.Reverse();

        var lineOf = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var count = Math.Max(1, mainChain.Count);
        // 985dd3d 的等角螺线：半径指数吃角度；index 模式则只吃提交序号。
        var angleRadius = !string.Equals(layout.RadiusMode, "index", StringComparison.OrdinalIgnoreCase);
        var b = angleRadius
            ? (count > 1 && step > 1e-9
                ? Math.Log(radiusMax / radiusMin) / ((count - 1) * step)
                : 0.02)
            : (count > 1
                ? Math.Log(radiusMax / radiusMin) / (count - 1)
                : 0.05);
        b = angleRadius ? Math.Clamp(b, 0.01, 0.60) : Math.Clamp(b, 0.0005, 0.20);

        for (var n = 0; n < mainChain.Count; n++)
        {
            lineOf[mainChain[n]] = 0;
            var theta = n * step;
            points[mainChain[n]] = new SpiralPoint(
                theta,
                angleRadius ? radiusMin * Math.Exp(b * theta) : radiusMin * Math.Exp(b * n),
                n * Math.Sin(theta),
                n);
        }

        // 其他分支：沿第一父链回溯到已分配的点（分叉点），再从分叉点继续螺线。
        var branchIndex = 1;
        foreach (var tip in records)
        {
            if (points.ContainsKey(tip.Sha))
            {
                continue;
            }

            var chain = new List<string>();
            string? forkSha = null;
            var current = tip.Sha;

            while (!string.IsNullOrEmpty(current) &&
                   indexBySha.TryGetValue(current, out var index) &&
                   !points.ContainsKey(current))
            {
                chain.Add(current);
                var parents = records[index].Parents;
                current = parents.FirstOrDefault(p => indexBySha.ContainsKey(p));
            }

            if (!string.IsNullOrEmpty(current) && points.ContainsKey(current))
            {
                forkSha = current;
            }

            chain.Reverse(); // 靠近分叉点的在前
            foreach (var chainSha in chain)
            {
                lineOf[chainSha] = branchIndex;
            }

            var fork = forkSha is not null ? points[forkSha] : (SpiralPoint?)null;

            for (var k = 0; k < chain.Count; k++)
            {
                var local = k + 1;
                var theta = (fork?.Theta ?? 0) + (local * step);
                var n = (fork?.N ?? 0) + local;
                var radius = angleRadius
                    ? (fork?.Radius ?? radiusMin) * Math.Exp(b * local * step)
                    : radiusMin * Math.Exp(b * n);
                var z = n * Math.Sin(theta);

                points[chain[k]] = new SpiralPoint(theta, radius, z, n);
            }

            branchIndex++;
        }

        var maxRadius = Math.Max(0.0001, points.Values.Max(p => p.Radius));
        var maxAbsZ = Math.Max(0.0001, points.Values.Max(p => Math.Abs(p.Z)));

        var nodes = new StarNode[records.Count];
        var edges = new List<StarEdge>(records.Count * 2);

        for (var i = 0; i < records.Count; i++)
        {
            var record = records[i];
            var point = points.TryGetValue(record.Sha, out var spiral)
                ? spiral
                : new SpiralPoint(i * step, radiusMin, 0, i);

            var horizontal = (point.Radius / maxRadius) * layout.HorizontalScale;
            var x = 0.5 + (Math.Cos(point.Theta) * horizontal);
            var zAxis = 0.5 + (Math.Sin(point.Theta) * horizontal);
            var shear = (point.Z / maxAbsZ) * layout.VerticalScale;
            var thicknessOffset = (Hash01(record.Sha + ":thickness") - 0.5) * 2.0;
            var y = 0.5 + shear + (thicknessOffset * layout.Thickness);

            nodes[i] = new StarNode(
                Sha: record.Sha,
                Index: i,
                X: (float)x,
                Y: (float)y,
                Z: (float)zAxis,
                ColorKey: lineOf.TryGetValue(record.Sha, out var line) ? line : 0,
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

            var childLine = lineOf.TryGetValue(record.Sha, out var ownLine) ? ownLine : 0;
            for (var p = 0; p < record.Parents.Count; p++)
            {
                var parent = record.Parents[p];
                if (!indexBySha.TryGetValue(parent, out var parentIndex) || parentIndex == i)
                {
                    continue;
                }

                var parentLine = lineOf.TryGetValue(parent, out var pl) ? pl : childLine;
                var kind = p > 0 ? 2 : (parentLine != childLine ? 1 : 0);
                edges.Add(new StarEdge(i, parentIndex, kind));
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
        var hash = HashCode(value) & 0x7fffffff;
        return hash / (double)int.MaxValue;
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
