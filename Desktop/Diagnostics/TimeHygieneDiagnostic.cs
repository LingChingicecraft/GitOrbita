using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GitOrbita.Repository;
using GitOrbita.Repository.Structures;
using Repo = GitOrbita.Repository.Repository;

namespace GitOrbita.Desktop.Diagnostics;

/// <summary>
/// 历时·内部：沿提交历史检查时间与身份卫生（时区跳变、作者/提交者不一致、时间倒流）。
/// </summary>
public static class TimeHygieneDiagnostic
{
    private const int MaxCommits = 2000;
    private const int MaxFindings = 300;
    // 全球时区偏移按 15 分钟量化：半时区（+5:30）与地方时区（+5:45）都存在。
    private static readonly TimeSpan TimeZoneJumpThreshold = TimeSpan.FromMinutes(30);

    public static async Task<DiagnosticResult> RunAsync(string repositoryPath, CancellationToken ct)
    {
        try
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

            if (tips.Count == 0)
            {
                return NotApplicable("仓库没有提交");
            }

            var commits = new Dictionary<ContentAddress, CommitInfo>();
            var queue = new Queue<ContentAddress>();
            foreach (var tip in tips.Distinct())
            {
                queue.Enqueue(tip);
            }

            while (queue.Count > 0 && commits.Count < MaxCommits)
            {
                ct.ThrowIfCancellationRequested();
                var sha = queue.Dequeue();
                if (commits.ContainsKey(sha))
                {
                    continue;
                }

                var commit = await repository.GetCommitAsync(sha);
                if (commit is null)
                {
                    continue;
                }

                commits[sha] = new CommitInfo
                {
                    Sha = sha,
                    Parents = commit.Parents.ToArray(),
                    Author = commit.Author,
                    Committer = commit.Committer,
                };

                foreach (var parent in commit.Parents)
                {
                    queue.Enqueue(parent);
                }
            }

            var findings = new List<DiagnosticFinding>();

            foreach (var child in commits.Values)
            {
                ct.ThrowIfCancellationRequested();

                foreach (var parentSha in child.Parents)
                {
                    if (!commits.TryGetValue(parentSha, out var parent))
                    {
                        continue;
                    }

                    if (child.Committer.Date < parent.Committer.Date)
                    {
                        findings.Add(new DiagnosticFinding
                        {
                            Severity = DiagnosticSeverity.Warning,
                            Rule = "time-reversal",
                            Title = "提交时间早于父提交",
                            Detail =
                                $"{Short(child.Sha)} 的提交时间早于父提交 {Short(parent.Sha)}" +
                                $"（{child.Committer.Date:yyyy-MM-dd HH:mm} < {parent.Committer.Date:yyyy-MM-dd HH:mm}）" +
                                "，可能来自时钟偏差或历史改写。",
                            CommitSha = child.Sha.ToString(),
                            RelatedSha = parent.Sha.ToString(),
                        });
                    }


                }

                if (!IsPlatformCommitter(child.Committer) && !SameEmail(child.Author, child.Committer))
                {
                    findings.Add(new DiagnosticFinding
                    {
                        Severity = DiagnosticSeverity.Info,
                        Rule = "identity-mismatch",
                        Title = "作者与提交者不同",
                        Detail =
                            $"{Short(child.Sha)}：作者 {child.Author.Name} <{child.Author.MailAddress}>， " +
                            $"提交者 {child.Committer.Name} <{child.Committer.MailAddress}>" +
                            "，常见于网页编辑、rebase 或代提交。",
                        CommitSha = child.Sha.ToString(),
                    });
                }

                if (findings.Count >= MaxFindings)
                {
                    break;
                }
            }


            // 时区跳变按“同一个提交者”的时间线判断：跨人跳时区是多人协作的常态，不是问题。
            var byCommitter = commits.Values
                .GroupBy(c => (c.Committer.MailAddress ?? c.Committer.Name).ToLowerInvariant())
                .Where(g => g.Count() > 1);

            foreach (var group in byCommitter)
            {
                var timeline = group.OrderBy(c => c.Committer.Date).ThenBy(c => c.Sha.ToString(), StringComparer.Ordinal).ToList();
                for (var i = 1; i < timeline.Count; i++)
                {
                    var previous = timeline[i - 1];
                    var current = timeline[i];
                    var offsetJump = Math.Abs(
                        (current.Committer.Date.Offset - previous.Committer.Date.Offset).TotalHours);
                    if (offsetJump < TimeZoneJumpThreshold.TotalHours)
                    {
                        continue;
                    }

                    findings.Add(new DiagnosticFinding
                    {
                        Severity = DiagnosticSeverity.Info,
                        Rule = "timezone-jump",
                        Title = "提交时区不一致",
                        Detail =
                            $"提交者 {current.Committer.Name} 在 {Short(previous.Sha)} 与 {Short(current.Sha)} 之间 " +
                            $"时区偏移相差 {FormatJump(offsetJump)}" +
                            $"（{FormatOffset(previous.Committer.Date)} → {FormatOffset(current.Committer.Date)}）" +
                            (Math.Abs(offsetJump - 1.0) < 0.01
                                ? "，夏令时切换也会产生 1 小时变化。"
                                : "，可能来自时区设置变化或跨时区提交。"),
                        CommitSha = current.Sha.ToString(),
                        RelatedSha = previous.Sha.ToString(),
                    });

                    if (findings.Count >= MaxFindings)
                    {
                        break;
                    }
                }

                if (findings.Count >= MaxFindings)
                {
                    break;
                }
            }

            var ordered = findings
                .OrderByDescending(f => f.Severity)
                .ThenBy(f => f.CommitSha, StringComparer.Ordinal)
                .ToList();

            var truncated = commits.Count >= MaxCommits ? "（已达扫描上限）" : string.Empty;
            return new DiagnosticResult
            {
                Applicability = DiagnosticApplicability.Applicable,
                Findings = ordered,
                ScannedCommits = commits.Count,
                ScopeDescription = $"最近 {commits.Count} 条提交{truncated}",
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new DiagnosticResult
            {
                Applicability = DiagnosticApplicability.Error,
                ApplicabilityReason = $"{ex.GetType().Name}: {ex.Message}",
                Findings = Array.Empty<DiagnosticFinding>(),
            };
        }
    }

    private static DiagnosticResult NotApplicable(string reason) => new()
    {
        Applicability = DiagnosticApplicability.NotApplicable,
        ApplicabilityReason = reason,
        Findings = Array.Empty<DiagnosticFinding>(),
    };

    private static bool SameEmail(Signature author, Signature committer) =>
        string.Equals(
            author.MailAddress ?? string.Empty,
            committer.MailAddress ?? string.Empty,
            StringComparison.OrdinalIgnoreCase);

    // 平台/机器人代提交是正常行为，不当作身份不一致。
    private static bool IsPlatformCommitter(Signature committer)
    {
        var mail = committer.MailAddress ?? string.Empty;
        return mail.Equals("noreply@github.com", StringComparison.OrdinalIgnoreCase) ||
               mail.EndsWith("@users.noreply.github.com", StringComparison.OrdinalIgnoreCase) ||
               mail.Equals("noreply@gitlab.com", StringComparison.OrdinalIgnoreCase) ||
               mail.Equals("noreply@bitbucket.org", StringComparison.OrdinalIgnoreCase);
    }

    private static string Short(ContentAddress sha) => sha.ToString()[..7];

    private static string FormatJump(double hours) =>
        hours < 1 ? $"{hours * 60:0} 分钟" : $"{hours:0.#} 小时";

    private static string FormatOffset(DateTimeOffset value) =>
        $"UTC{value.Offset.TotalHours:+0.#;-0.#;0}";

    private sealed class CommitInfo
    {
        public required ContentAddress Sha { get; init; }

        public required ContentAddress[] Parents { get; init; }

        public required Signature Author { get; init; }

        public required Signature Committer { get; init; }
    }
}
