using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GitOrbita.Desktop.Remote;
using GitOrbita.Repository.Session;

namespace GitOrbita.Desktop.Diagnostics;

/// <summary>
/// 历时·外部（最小骨架）：比较本次远端 refs 与上一次观测，记录观测历史。
/// 首次运行没有历史 → 不适用（D14），但仍写入本次观测。
/// </summary>
public static class EvolutionDiagnostic
{
    private const int MaxFindings = 100;

    public static async Task<DiagnosticResult> RunAsync(
        string repositoryPath,
        string remoteName,
        CancellationToken ct)
    {
        try
        {
            var opened = await RepositorySessions.OpenAsync(repositoryPath, ct);
            if (!opened.Succeeded)
            {
                return Error(opened.Error?.Message ?? "无法打开仓库");
            }

            await using var session = opened.Session!;
            var remotes = await session.ReadRemotesAsync(ct);
            var remote = remotes.FirstOrDefault(r => r.Name == remoteName);
            if (remote is null)
            {
                return new DiagnosticResult
                {
                    Applicability = DiagnosticApplicability.NotApplicable,
                    ApplicabilityReason = $"仓库未配置远端：{remoteName}",
                    Findings = Array.Empty<DiagnosticFinding>(),
                    ScopeDescription = "未探测",
                };
            }

            var probe = await new GitLsRemoteProbe().ProbeAsync(
                repositoryPath, remoteName, allowCredential: false, ct);

            if (!probe.Succeeded)
            {
                return new DiagnosticResult
                {
                    Applicability = probe.Applicability,
                    ApplicabilityReason = probe.Message,
                    Findings = Array.Empty<DiagnosticFinding>(),
                    ScopeDescription = $"远端 {remoteName}：探测未完成",
                };
            }

            var history = ObservationStore.Load(repositoryPath, remoteName);
            var current = new RemoteObservation
            {
                ObservedAt = DateTimeOffset.Now,
                RepositoryPath = repositoryPath,
                RemoteName = remoteName,
                RemoteUrl = remote.Url,
                Refs = probe.Refs
                    .Select(r => new ObservedRef { Name = r.Name, Address = r.Address })
                    .ToList(),
            };

            if (history.Count == 0)
            {
                ObservationStore.Append(repositoryPath, remoteName, current);
                return new DiagnosticResult
                {
                    Applicability = DiagnosticApplicability.NotApplicable,
                    ApplicabilityReason = "首次运行：已记录本次观测，暂无可比较的历史",
                    Findings = Array.Empty<DiagnosticFinding>(),
                    ScopeDescription = $"远端 {remoteName}：{probe.Refs.Count} 个 ref",
                };
            }

            var findings = Compare(history[^1], current);
            ObservationStore.Append(repositoryPath, remoteName, current);

            return new DiagnosticResult
            {
                Applicability = DiagnosticApplicability.Applicable,
                Findings = findings,
                ScopeDescription =
                    $"基于 {history.Count} 次历史观测（最早 {history[0].ObservedAt:yyyy-MM-dd HH:mm}）",
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return Error($"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private static List<DiagnosticFinding> Compare(RemoteObservation previous, RemoteObservation current)
    {
        var findings = new List<DiagnosticFinding>();
        var before = previous.Refs
            .GroupBy(r => r.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Address, StringComparer.Ordinal);
        var after = current.Refs
            .GroupBy(r => r.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Address, StringComparer.Ordinal);

        foreach (var name in after.Keys.Except(before.Keys, StringComparer.Ordinal))
        {
            findings.Add(new DiagnosticFinding
            {
                Severity = DiagnosticSeverity.Info,
                Rule = "remote-ref-added",
                Title = "远端引用新增",
                Detail = $"{name} → {Short(after[name])}",
                CommitSha = after[name],
            });
        }

        foreach (var name in before.Keys.Except(after.Keys, StringComparer.Ordinal))
        {
            findings.Add(new DiagnosticFinding
            {
                Severity = DiagnosticSeverity.Info,
                Rule = "remote-ref-removed",
                Title = "远端引用删除",
                Detail = $"{name}（原 {Short(before[name])}）",
                RelatedSha = before[name],
            });
        }

        foreach (var name in before.Keys.Intersect(after.Keys, StringComparer.Ordinal))
        {
            if (string.Equals(before[name], after[name], StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            findings.Add(new DiagnosticFinding
            {
                Severity = DiagnosticSeverity.Info,
                Rule = "remote-ref-changed",
                Title = "远端引用指向变化",
                Detail = $"{name}：{Short(before[name])} → {Short(after[name])}",
                CommitSha = after[name],
                RelatedSha = before[name],
            });
        }

        return findings
            .OrderBy(f => f.Rule, StringComparer.Ordinal)
            .ThenBy(f => f.Detail, StringComparer.Ordinal)
            .Take(MaxFindings)
            .ToList();
    }

    private static DiagnosticResult Error(string message) => new()
    {
        Applicability = DiagnosticApplicability.Error,
        ApplicabilityReason = message,
        Findings = Array.Empty<DiagnosticFinding>(),
        ScopeDescription = "对比失败",
    };

    private static string Short(string sha) => sha.Length >= 7 ? sha[..7] : sha;
}
