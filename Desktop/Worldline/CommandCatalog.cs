using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Media;

namespace GitOrbita.Desktop.Worldline;

/// <summary>
/// One command definition shared by the builder and the read-only catalog.
/// Buildable definitions carry a <see cref="CommandKind"/>; reference-only
/// entries are still shown in the catalog.
/// </summary>
public sealed class CommandDefinition
{
    public required string Id { get; init; }

    public required string CommandText { get; init; }

    public required string Description { get; init; }

    public required string Category { get; init; }

    /// <summary>Typical verdict; the actual verdict can depend on repository state.</summary>
    public required string Verdict { get; init; }

    public int UsageRank { get; init; } = 100;

    public bool Buildable { get; init; }

    public CommandKind? Kind { get; init; }

    /// <summary>Commit builder: type dropdown + optional scope + message input.</summary>
    public bool SupportsCommitParameters { get; init; }

    public bool SupportsPathParameter { get; init; }

    public bool SupportsBranchParameter { get; init; }

    public string Command => this.CommandText;

    public string Badge => this.Verdict switch
    {
        "Advance" => "推进",
        "Rewrite" => "改写",
        "Erase" => "擦除",
        _ => this.Verdict,
    };

    public IBrush BadgeBrush => this.Verdict switch
    {
        "Advance" => new SolidColorBrush(Color.Parse("#7EE787")),
        "Rewrite" => new SolidColorBrush(Color.Parse("#FFD166")),
        "Erase" => new SolidColorBrush(Color.Parse("#FF6B6B")),
        _ => new SolidColorBrush(Color.Parse("#8AA4C8")),
    };
}

public static class CommandCatalog
{
    public static IReadOnlyList<CommandDefinition> All { get; } = new[]
    {
        Entry("status", "git status", "查看工作区与暂存区状态", "基础", "Advance", 1, buildable: true, kind: CommandKind.Inspect),
        Entry("add", "git add <path>", "把文件改动加入暂存区", "提交", "Advance", 2, buildable: true, kind: CommandKind.AddPath, pathParameter: true),
        Entry(
            "commit",
            "git commit -m \"type(scope): message\"",
            "把暂存内容提交到本地仓库",
            "提交",
            "Advance",
            3,
            buildable: true,
            kind: CommandKind.Commit,
            commitParameters: true),
        Entry("log", "git log --oneline", "查看提交历史", "历史", "Advance", 4, buildable: true, kind: CommandKind.Inspect),
        Entry("diff", "git diff", "查看未暂存的改动", "历史", "Advance", 5, buildable: true, kind: CommandKind.Inspect),
        Entry("pull", "git pull", "拉取并合并远端分支", "远端", "Advance", 6, buildable: true, kind: CommandKind.Inspect),
        Entry("push", "git push", "推送本地提交到远端", "远端", "Advance", 7, buildable: true, kind: CommandKind.Inspect),
        Entry("fetch", "git fetch", "拉取远端引用，不合并", "远端", "Advance", 8, buildable: true, kind: CommandKind.Inspect),
        Entry("switch", "git switch <branch>", "切换到另一个分支", "分支", "Advance", 9, buildable: true, kind: CommandKind.SwitchBranch, branchParameter: true),
        Entry("branch-list", "git branch", "列出本地分支", "分支", "Advance", 10, buildable: true, kind: CommandKind.Inspect),
        Entry("stash", "git stash", "暂存当前修改", "清理", "Advance", 11, buildable: true, kind: CommandKind.Inspect),
        Entry("stash-pop", "git stash pop", "恢复暂存的修改", "清理", "Advance", 12, buildable: true, kind: CommandKind.Inspect),
        Entry("merge", "git merge <branch>", "把另一个分支合并进来", "分支", "Advance", 13, buildable: true, kind: CommandKind.Inspect, branchParameter: true),
        Entry("reset-soft", "git reset --soft HEAD~1", "回退提交，保留工作区", "回退", "Rewrite", 14, buildable: true, kind: CommandKind.ResetSoft),
        Entry("clean", "git clean -fd", "删除未跟踪文件", "清理", "Erase", 15, buildable: true, kind: CommandKind.CleanUntracked),
        Entry("restore", "git restore <path>", "丢弃单个文件的修改", "回退", "Erase", 16, buildable: true, kind: CommandKind.RestorePath, pathParameter: true),
        Entry("reset-hard", "git reset --hard HEAD", "回退并丢弃工作区内容", "回退", "Erase", 17, buildable: true, kind: CommandKind.ResetHard),
        Entry(
            "branch-delete",
            "git branch -D <name>",
            "删除本地分支，旧提交变悬空",
            "分支",
            "Rewrite",
            18,
            buildable: true,
            kind: CommandKind.DeleteBranch,
            branchParameter: true),
        Entry("rebase", "git rebase <branch>", "变基，旧提交失去引用", "分支", "Rewrite", 19, buildable: true, kind: CommandKind.ResetSoft, branchParameter: true),
        Entry("reset-mixed", "git reset --mixed HEAD~1", "回退提交与暂存区", "回退", "Rewrite", 20, buildable: true, kind: CommandKind.ResetSoft),
        Entry("branch-create", "git branch <name>", "创建分支", "分支", "Advance", 21),
        Entry("stash-drop", "git stash drop", "丢弃 stash，对象变悬空", "清理", "Rewrite", 22),
        Entry("tag", "git tag <name>", "在当前提交上创建标签", "标签", "Advance", 23),
        Entry("push-force", "git push --force", "强制推送，远端旧提交变悬空", "远端", "Rewrite", 24),
        Entry("reflog", "git reflog", "查看引用移动记录", "历史", "Advance", 25, buildable: true, kind: CommandKind.Inspect),
        Entry("show", "git show --stat HEAD", "查看最近一次提交的改动摘要", "历史", "Advance", 26, buildable: true, kind: CommandKind.Inspect),
        Entry("remote", "git remote -v", "列出远端地址", "远端", "Advance", 27, buildable: true, kind: CommandKind.Inspect),
        Entry("stash-list", "git stash list", "列出 stash 记录", "清理", "Advance", 28, buildable: true, kind: CommandKind.Inspect),
        Entry("config-list", "git config --list", "列出当前仓库的配置", "基础", "Advance", 29, buildable: true, kind: CommandKind.Inspect),
    };

    public static CommandDefinition Get(string id) =>
        All.First(definition => string.Equals(definition.Id, id, StringComparison.Ordinal));

    public static IReadOnlyList<CommandDefinition> Buildable { get; } =
        All.Where(definition => definition.Buildable)
            .OrderBy(definition => definition.UsageRank)
            .ToArray();

    public static IReadOnlyList<CommandDefinition> ReferenceOnly { get; } =
        All.Where(definition => !definition.Buildable)
            .OrderBy(definition => definition.UsageRank)
            .ToArray();

    private static CommandDefinition Entry(
        string id,
        string command,
        string description,
        string category,
        string verdict,
        int usageRank,
        bool buildable = false,
        CommandKind? kind = null,
        bool commitParameters = false,
        bool pathParameter = false,
        bool branchParameter = false) =>
        new()
        {
            Id = id,
            CommandText = command,
            Description = description,
            Category = category,
            Verdict = verdict,
            UsageRank = usageRank,
            Buildable = buildable,
            Kind = kind,
            SupportsCommitParameters = commitParameters,
            SupportsPathParameter = pathParameter,
            SupportsBranchParameter = branchParameter,
        };
}
