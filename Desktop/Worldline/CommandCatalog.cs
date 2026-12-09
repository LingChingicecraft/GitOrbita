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
        Entry("status", "git status", "查看工作区与暂存区状态", "基础", "Advance"),
        Entry(
            "add",
            "git add <path>",
            "把文件改动加入暂存区",
            "提交",
            "Advance",
            buildable: true,
            kind: CommandKind.AddPath,
            pathParameter: true),
        Entry(
            "commit",
            "git commit -m \"type(scope): message\"",
            "把暂存内容提交到本地仓库",
            "提交",
            "Advance",
            buildable: true,
            kind: CommandKind.Commit,
            commitParameters: true),
        Entry("log", "git log --oneline", "查看提交历史", "历史", "Advance"),
        Entry("diff", "git diff", "查看未暂存的改动", "历史", "Advance"),
        Entry("branch-list", "git branch", "列出本地分支", "分支", "Advance"),
        Entry(
            "switch",
            "git switch <branch>",
            "切换到另一个分支",
            "分支",
            "Advance",
            buildable: true,
            kind: CommandKind.SwitchBranch,
            branchParameter: true),
        Entry("branch-create", "git branch <name>", "创建分支", "分支", "Advance"),
        Entry(
            "branch-delete",
            "git branch -D <name>",
            "删除本地分支，旧提交变悬空",
            "分支",
            "Rewrite",
            buildable: true,
            kind: CommandKind.DeleteBranch,
            branchParameter: true),
        Entry("merge", "git merge <branch>", "把另一个分支合并进来", "分支", "Advance"),
        Entry("rebase", "git rebase <branch>", "变基，旧提交失去引用", "分支", "Rewrite"),
        Entry(
            "reset-soft",
            "git reset --soft HEAD~1",
            "回退提交，保留工作区",
            "回退",
            "Rewrite",
            buildable: true,
            kind: CommandKind.ResetSoft),
        Entry("reset-mixed", "git reset --mixed HEAD~1", "回退提交与暂存区", "回退", "Rewrite"),
        Entry(
            "reset-hard",
            "git reset --hard HEAD",
            "回退并丢弃工作区内容",
            "回退",
            "Erase",
            buildable: true,
            kind: CommandKind.ResetHard),
        Entry("restore", "git restore <path>", "丢弃单个文件的修改", "回退", "Erase"),
        Entry(
            "clean",
            "git clean -fd",
            "删除未跟踪文件",
            "清理",
            "Erase",
            buildable: true,
            kind: CommandKind.CleanUntracked),
        Entry("stash", "git stash", "暂存当前修改", "清理", "Advance"),
        Entry("stash-pop", "git stash pop", "恢复暂存的修改", "清理", "Advance"),
        Entry("stash-drop", "git stash drop", "丢弃 stash，对象变悬空", "清理", "Rewrite"),
        Entry("fetch", "git fetch", "拉取远端引用，不合并", "远端", "Advance"),
        Entry("pull", "git pull", "拉取并合并远端分支", "远端", "Advance"),
        Entry("push", "git push", "推送本地提交到远端", "远端", "Advance"),
        Entry("push-force", "git push --force", "强制推送，远端旧提交变悬空", "远端", "Rewrite"),
        Entry("tag", "git tag <name>", "在当前提交上创建标签", "标签", "Advance"),
    };

    public static CommandDefinition Get(string id) =>
        All.First(definition => string.Equals(definition.Id, id, StringComparison.Ordinal));

    private static CommandDefinition Entry(
        string id,
        string command,
        string description,
        string category,
        string verdict,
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
            Buildable = buildable,
            Kind = kind,
            SupportsCommitParameters = commitParameters,
            SupportsPathParameter = pathParameter,
            SupportsBranchParameter = branchParameter,
        };
}
