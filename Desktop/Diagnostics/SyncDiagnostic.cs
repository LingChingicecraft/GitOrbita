using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GitOrbita.Desktop.Remote;
using GitOrbita.Repository.Session;

namespace GitOrbita.Desktop.Diagnostics;

/// <summary>
/// 共时·外部（最小骨架）：远端 refs 与本地远程跟踪分支的对比。
/// 只比较 ref 指向，不计算 ahead/behind（对象缺失时不能猜）。
/// </summary>
public static class SyncDiagnostic
{
    public sealed record Outcome(DiagnosticResult Result, RemoteProbeResult Probe);

    public static async Task<Outcome> RunAsync(
        string repositoryPath,
        string remoteName,
        bool allowCredential,
        CancellationToken ct)
    {
        try
        {
            var opened = await RepositorySessions.OpenAsync(repositoryPath, ct);
            if (!opened.Succeeded)
            {
                return Error(
                    opened.Error?.Message ?? "无法打开仓库",
                    RemoteProbeFailure.Unknown);
            }

            await using var session = opened.Session!;

            var remotes = await session.ReadRemotesAsync(ct);
            var remote = remotes.FirstOrDefault(r => r.Name == remoteName);
            if (remote is null)
            {
                return new Outcome(
                    new DiagnosticResult
                    {
                        Applicability = DiagnosticApplicability.NotApplicable,
                        ApplicabilityReason = $"仓库未配置远端：{remoteName}",
                        Findings = Array.Empty<DiagnosticFinding>(),
                        ScopeDescription = "未探测",
                    },
                    new RemoteProbeResult
                    {
                        Applicability = DiagnosticApplicability.NotApplicable,
                        Failure = RemoteProbeFailure.None,
                        Refs = Array.Empty<RemoteProbeRef>(),
                        SymbolicRefs = Array.Empty<RemoteProbeSymref>(),
                        Message = $"仓库未配置远端：{remoteName}",
                    });
            }

            var probe = await new GitLsRemoteProbe().ProbeAsync(
                repositoryPath, remoteName, allowCredential, ct);
            probe.RemoteUrl = remote.Url;

            if (!probe.Succeeded)
            {
                return new Outcome(
                    new DiagnosticResult
                    {
                        Applicability = probe.Applicability,
                        ApplicabilityReason = probe.Message,
                        Findings = Array.Empty<DiagnosticFinding>(),
                        ScopeDescription = $"远端 {remoteName}：探测未完成",
                    },
                    probe);
            }

            var snapshot = await session.ReadSnapshotAsync(ct);
            var findings = Compare(snapshot.RemoteBranches, remoteName, probe);
            var remoteBranches = probe.Refs.Count(
                r => r.Name.StartsWith("refs/heads/", StringComparison.Ordinal));

            return new Outcome(
                new DiagnosticResult
                {
                    Applicability = DiagnosticApplicability.Applicable,
                    Findings = findings,
                    ScopeDescription =
                        $"远端 {remoteName}：{remoteBranches} 个分支 / 暂存对比本地跟踪分支",
                },
                probe);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return Error($"{ex.GetType().Name}: {ex.Message}", RemoteProbeFailure.Unknown);
        }
    }

    private static Outcome Error(string message, RemoteProbeFailure failure) => new(
        new DiagnosticResult
        {
            Applicability = DiagnosticApplicability.Error,
            ApplicabilityReason = message,
            Findings = Array.Empty<DiagnosticFinding>(),
            ScopeDescription = "对比失败",
        },
        new RemoteProbeResult
        {
            Applicability = DiagnosticApplicability.Error,
            Failure = failure,
            Refs = Array.Empty<RemoteProbeRef>(),
            SymbolicRefs = Array.Empty<RemoteProbeSymref>(),
            Message = message,
        });

    private static List<DiagnosticFinding> Compare(
        IReadOnlyList<RefInfo> remoteBranches,
        string remoteName,
        RemoteProbeResult probe)
    {
        var findings = new List<DiagnosticFinding>();
        var localRemoteBranches = remoteBranches
            .GroupBy(b => b.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        foreach (var reference in probe.Refs)
        {
            const string headsPrefix = "refs/heads/";
            if (!reference.Name.StartsWith(headsPrefix, StringComparison.Ordinal))
            {
                continue;
            }

            var branchName = reference.Name[headsPrefix.Length..];
            var localName = remoteName + "/" + branchName;

            if (!localRemoteBranches.TryGetValue(localName, out var local))
            {
                findings.Add(new DiagnosticFinding
                {
                    Severity = DiagnosticSeverity.Info,
                    Rule = "remote-only-branch",
                    Title = "本地缺少远端跟踪分支",
                    Detail = $"{reference.Name} → {Short(reference.Address)}，本地没有 {localName}。",
                    RelatedSha = reference.Address,
                });
                continue;
            }

            if (!string.Equals(local.Address, reference.Address, StringComparison.OrdinalIgnoreCase))
            {
                findings.Add(new DiagnosticFinding
                {
                    Severity = DiagnosticSeverity.Info,
                    Rule = "tracking-out-of-sync",
                    Title = "远端与本地跟踪不一致",
                    Detail =
                        $"{branchName}：远端 {Short(reference.Address)}，本地 {localName} {Short(local.Address)}" +
                        "（仅比较 ref 指向，未计算 ahead/behind）。",
                    CommitSha = reference.Address,
                    RelatedSha = local.Address,
                });
            }
        }

        var remoteNames = probe.Refs
            .Where(r => r.Name.StartsWith("refs/heads/", StringComparison.Ordinal))
            .Select(r => r.Name["refs/heads/".Length..])
            .ToHashSet(StringComparer.Ordinal);

        foreach (var local in localRemoteBranches.Keys)
        {
            if (!local.StartsWith(remoteName + "/", StringComparison.Ordinal) ||
                local.EndsWith("/HEAD", StringComparison.Ordinal))
            {
                continue;
            }

            var branchName = local[(remoteName.Length + 1)..];
            if (!remoteNames.Contains(branchName))
            {
                findings.Add(new DiagnosticFinding
                {
                    Severity = DiagnosticSeverity.Info,
                    Rule = "tracking-only-branch",
                    Title = "远端已无该分支",
                    Detail = $"本地仍有跟踪分支 {local}，远端 refs/heads/{branchName} 不存在。",
                });
            }
        }

        return findings
            .OrderBy(f => f.Rule, StringComparer.Ordinal)
            .ThenBy(f => f.Detail, StringComparer.Ordinal)
            .ToList();
    }

    private static string Short(string sha) => sha.Length >= 7 ? sha[..7] : sha;
}
