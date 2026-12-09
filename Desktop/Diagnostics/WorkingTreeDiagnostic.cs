using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GitOrbita.Repository;
using GitOrbita.Repository.Structures;
using Repo = GitOrbita.Repository.Repository;

namespace GitOrbita.Desktop.Diagnostics;

/// <summary>
/// 共时·内部：检查当前工作区的文件卫生（未提交改动、未跟踪文件、大小写冲突、行尾混用、.gitignore）。
/// </summary>
public static class WorkingTreeDiagnostic
{
    private const int MaxEolFiles = 200;
    private const int MaxHeadPaths = 5000;

    public static async Task<DiagnosticResult> RunAsync(string repositoryPath, CancellationToken ct)
    {
        try
        {
            using var repository = await Repo.Factory.OpenStructureAsync(repositoryPath);

            var status = await repository.GetWorkingDirectoryStatusAsync(ct);

            var staged = status.StagedFiles.ToArray();
            var unstaged = status.UnstagedFiles.ToArray();
            var untracked = status.UntrackedFiles
                .Where(f => f.Status != FileStatus.Ignored)
                .ToArray();
            var ignoredCount = status.UntrackedFiles.Count(f => f.Status == FileStatus.Ignored);

            var findings = new List<DiagnosticFinding>();

            // 未提交改动：暂存 + 未暂存。
            var changed = staged
                .Concat(unstaged)
                .GroupBy(f => f.Path, StringComparer.Ordinal)
                .Select(g => g.First())
                .ToArray();

            if (changed.Length > 0)
            {
                findings.Add(new DiagnosticFinding
                {
                    Severity = DiagnosticSeverity.Info,
                    Rule = "dirty-worktree",
                    Title = "工作区有未提交改动",
                    Detail =
                        $"{changed.Length} 个文件（暂存 {staged.Length} / 未暂存 {unstaged.Length}）：" +
                        Sample(changed.Select(f => f.Path)),
                    Path = changed[0].Path,
                });
            }

            // 未跟踪文件（已忽略的不算）。
            if (untracked.Length > 0)
            {
                findings.Add(new DiagnosticFinding
                {
                    Severity = untracked.Length > 200
                        ? DiagnosticSeverity.Warning
                        : DiagnosticSeverity.Info,
                    Rule = "untracked-files",
                    Title = "存在未跟踪文件",
                    Detail = $"{untracked.Length} 个：{Sample(untracked.Select(f => f.Path))}",
                    Path = untracked[0].Path,
                });
            }

            // 忽略规则：工作区没有 .gitignore 是一个值得提示的缺口。
            if (Directory.Exists(Path.Combine(repositoryPath, ".git")) &&
                !File.Exists(Path.Combine(repositoryPath, ".gitignore")))
            {
                findings.Add(new DiagnosticFinding
                {
                    Severity = DiagnosticSeverity.Info,
                    Rule = "missing-gitignore",
                    Title = "未发现 .gitignore",
                    Detail = ignoredCount > 0
                        ? $"当前有 {ignoredCount} 个文件按全局/其他忽略规则处理；建议补充仓库级 .gitignore。"
                        : "仓库根目录没有 .gitignore，构建产物可能混入未跟踪文件。",
                    Path = ".gitignore",
                });
            }

            // 大小写冲突：工作区路径与 HEAD 树里的路径仅大小写不同。
            var headPaths = await GetHeadPathsAsync(repository, ct);
            var byLower = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in headPaths)
            {
                if (!byLower.TryGetValue(path, out var list))
                {
                    list = new List<string>();
                    byLower[path] = list;
                }

                list.Add(path);
            }

            foreach (var path in changed.Select(f => f.Path)
                         .Concat(untracked.Select(f => f.Path))
                         .Distinct(StringComparer.Ordinal))
            {
                if (!byLower.TryGetValue(path, out var matches))
                {
                    continue;
                }

                var conflict = matches.FirstOrDefault(
                    m => !string.Equals(m, path, StringComparison.Ordinal));
                if (conflict is not null)
                {
                    findings.Add(new DiagnosticFinding
                    {
                        Severity = DiagnosticSeverity.Warning,
                        Rule = "case-conflict",
                        Title = "路径大小写冲突",
                        Detail = $"工作区 {path} 与仓库中的 {conflict} 仅大小写不同。",
                        Path = path,
                    });
                }
            }

            // 行尾混用：只检查改动中的文本文件，避免扫描整棵工作区。
            foreach (var file in changed.Take(MaxEolFiles))
            {
                ct.ThrowIfCancellationRequested();

                var fullPath = Path.Combine(
                    repositoryPath, file.Path.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(fullPath))
                {
                    continue;
                }

                var info = new FileInfo(fullPath);
                if (info.Length == 0 || info.Length > 256 * 1024)
                {
                    continue;
                }

                var (crlf, lf, binary) = CountLineEndings(File.ReadAllBytes(fullPath));
                if (binary || crlf == 0 || lf == 0)
                {
                    continue;
                }

                findings.Add(new DiagnosticFinding
                {
                    Severity = DiagnosticSeverity.Info,
                    Rule = "mixed-eol",
                    Title = "行尾混用",
                    Detail = $"{file.Path}：CRLF {crlf} 行 / LF {lf} 行。",
                    Path = file.Path,
                });
            }

            var ordered = findings
                .OrderByDescending(f => f.Severity)
                .ThenBy(f => f.Rule, StringComparer.Ordinal)
                .ThenBy(f => f.Path, StringComparer.Ordinal)
                .ToList();

            return new DiagnosticResult
            {
                Applicability = DiagnosticApplicability.Applicable,
                Findings = ordered,
                ScopeDescription =
                    $"工作区：暂存 {staged.Length} / 未暂存 {unstaged.Length} / 未跟踪 {untracked.Length}",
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

    private static async Task<List<string>> GetHeadPathsAsync(
        StructuredRepository repository, CancellationToken ct)
    {
        var paths = new List<string>();
        if (repository.Head is not { } head)
        {
            return paths;
        }

        var commit = await repository.GetCommitAsync(head.Head);
        if (commit is null)
        {
            return paths;
        }

        var root = await commit.GetTreeRootAsync(ct);
        var stack = new Stack<(TreeEntry[] Entries, string Prefix)>();
        stack.Push((root.Children, string.Empty));

        while (stack.Count > 0 && paths.Count < MaxHeadPaths)
        {
            ct.ThrowIfCancellationRequested();
            var (entries, prefix) = stack.Pop();
            foreach (var entry in entries)
            {
                switch (entry)
                {
                    case TreeBlobEntry blob:
                        paths.Add(prefix + blob.Name);
                        break;
                    case TreeDirectoryEntry dir:
                        stack.Push((dir.Children, prefix + dir.Name + "/"));
                        break;
                }

                if (paths.Count >= MaxHeadPaths)
                {
                    break;
                }
            }
        }

        return paths;
    }

    private static (int Crlf, int Lf, bool Binary) CountLineEndings(byte[] bytes)
    {
        var crlf = 0;
        var lf = 0;
        for (var i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] == 0)
            {
                return (0, 0, true);
            }

            if (bytes[i] == (byte)'\r' && i + 1 < bytes.Length && bytes[i + 1] == (byte)'\n')
            {
                crlf++;
                i++;
            }
            else if (bytes[i] == (byte)'\n')
            {
                lf++;
            }
        }

        return (crlf, lf, false);
    }

    private static string Sample(IEnumerable<string> paths)
    {
        var list = paths.Take(6).ToList();
        var suffix = list.Count == 6 ? " …" : string.Empty;
        return string.Join("、", list) + suffix;
    }
}
