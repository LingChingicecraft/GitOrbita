using System.Collections.Generic;
using Avalonia.Media;

namespace GitOrbita.Desktop.Worldline;

/// <summary>
/// Read-only reference entry for the command catalog. The catalog has no copy
/// or terminal actions; it exists so users can learn commands even at depth 4.
/// </summary>
public sealed class CommandReferenceEntry
{
    public required string Command { get; init; }

    public required string Description { get; init; }

    public required string Category { get; init; }

    /// <summary>Typical verdict; the actual verdict can depend on repository state.</summary>
    public required string Verdict { get; init; }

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

public static class CommandReferenceCatalog
{
    public static IReadOnlyList<CommandReferenceEntry> All { get; } = new[]
    {
        Entry("git status", "查看工作区与暂存区状态", "基础", "Advance"),
        Entry("git add <path>", "把文件改动加入暂存区", "提交", "Advance"),
        Entry("git commit -m \"type(scope): message\"", "把暂存内容提交到本地仓库", "提交", "Advance"),
        Entry("git log --oneline", "查看提交历史", "历史", "Advance"),
        Entry("git diff", "查看未暂存的改动", "历史", "Advance"),
        Entry("git branch", "列出本地分支", "分支", "Advance"),
        Entry("git switch <branch>", "切换到另一个分支", "分支", "Advance"),
        Entry("git branch <name>", "创建分支", "分支", "Advance"),
        Entry("git branch -D <name>", "删除本地分支，旧提交变悬空", "分支", "Rewrite"),
        Entry("git merge <branch>", "把另一个分支合并进来", "分支", "Advance"),
        Entry("git rebase <branch>", "变基，旧提交失去引用", "分支", "Rewrite"),
        Entry("git reset --soft HEAD~1", "回退提交，保留工作区", "回退", "Rewrite"),
        Entry("git reset --mixed HEAD~1", "回退提交与暂存区", "回退", "Rewrite"),
        Entry("git reset --hard HEAD", "回退并丢弃工作区内容", "回退", "Erase"),
        Entry("git restore <path>", "丢弃单个文件的修改", "回退", "Erase"),
        Entry("git clean -fd", "删除未跟踪文件", "清理", "Erase"),
        Entry("git stash", "暂存当前修改", "清理", "Advance"),
        Entry("git stash pop", "恢复暂存的修改", "清理", "Advance"),
        Entry("git stash drop", "丢弃 stash，对象变悬空", "清理", "Rewrite"),
        Entry("git fetch", "拉取远端引用，不合并", "远端", "Advance"),
        Entry("git pull", "拉取并合并远端分支", "远端", "Advance"),
        Entry("git push", "推送本地提交到远端", "远端", "Advance"),
        Entry("git push --force", "强制推送，远端旧提交变悬空", "远端", "Rewrite"),
        Entry("git tag <name>", "在当前提交上创建标签", "标签", "Advance"),
    };

    private static CommandReferenceEntry Entry(
        string command, string description, string category, string verdict) =>
        new()
        {
            Command = command,
            Description = description,
            Category = category,
            Verdict = verdict,
        };
}
