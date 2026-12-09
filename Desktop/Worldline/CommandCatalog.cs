using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Media;

namespace GitOrbita.Desktop.Worldline;

/// <summary>
/// One command definition shared by the builder and the read-only catalog.
/// The builder renders <see cref="Template"/> using <see cref="Parameters"/>.
/// </summary>
public sealed class CommandDefinition
{
    public required string Id { get; init; }

    /// <summary>Human-readable command shown in the catalog.</summary>
    public required string CommandText { get; init; }

    /// <summary>Shell template with <c>{parameter}</c> placeholders.</summary>
    public string Template { get; init; } = string.Empty;

    public required string Description { get; init; }

    public required string Category { get; init; }

    /// <summary>Typical verdict; the actual verdict can depend on repository state.</summary>
    public required string Verdict { get; init; }

    public int UsageRank { get; init; } = 100;

    public bool Buildable { get; init; }

    public CommandKind? Kind { get; init; }

    public IReadOnlyList<CommandParameter> Parameters { get; init; } = [];

    public bool SupportsPathParameter =>
        this.Parameters.Any(parameter => parameter.Kind == CommandParameterKind.Path);

    public bool SupportsBranchParameter =>
        this.Parameters.Any(parameter => parameter.Kind == CommandParameterKind.Branch);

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
    private static readonly CommandOption[] CommitTypeOptions =
    [
        new("feat", "新功能"),
        new("fix", "修复缺陷"),
        new("style", "格式/空白，不改逻辑"),
        new("docs", "文档"),
        new("refactor", "重构，不改行为"),
        new("test", "测试"),
        new("chore", "杂务/构建"),
        new("perf", "性能"),
    ];

    private static readonly CommandParameter[] CommitParameters =
    [
        new()
        {
            Id = "type",
            Label = "类型",
            Kind = CommandParameterKind.Select,
            Options = CommitTypeOptions,
            Required = true,
        },
        new()
        {
            Id = "scope",
            Label = "范围",
            Kind = CommandParameterKind.Text,
            Placeholder = "范围",
            Optional = true,
            Prefix = "(",
            Suffix = ")",
            Pattern = "^[A-Za-z0-9._/-]{0,32}$",
            PatternError = "范围只能包含字母、数字、'.'、'_'、'-'、'/'，且不超过 32 字符。",
        },
        new()
        {
            Id = "message",
            Label = "说明",
            Kind = CommandParameterKind.Text,
            Placeholder = "说明",
            Required = true,
            Pattern = "^[^\\r\\n]+$",
            PatternError = "提交说明不能为空，且不能包含换行。",
            EscapeQuotes = true,
        },
    ];

    private static readonly CommandParameter[] PathParameter =
    [
        new()
        {
            Id = "path",
            Label = "路径",
            Kind = CommandParameterKind.Path,
            Placeholder = "路径",
        },
    ];

    private static readonly CommandParameter[] BranchParameter =
    [
        new()
        {
            Id = "branch",
            Label = "分支",
            Kind = CommandParameterKind.Branch,
            Required = true,
        },
    ];

    private static readonly CommandParameter[] NameParameter =
    [
        new()
        {
            Id = "name",
            Label = "名称",
            Kind = CommandParameterKind.Text,
            Placeholder = "名称",
            Required = true,
            Pattern = "^[^\\s]+$",
            PatternError = "名称不能包含空白字符。",
        },
    ];

    private static readonly CommandParameter[] RemoteParameter =
    [
        new()
        {
            Id = "remote",
            Label = "远端",
            Kind = CommandParameterKind.Remote,
            Required = true,
        },
    ];

    private static readonly CommandParameter[] TagParameter =
    [
        new()
        {
            Id = "tag",
            Label = "标签",
            Kind = CommandParameterKind.Tag,
            Required = true,
        },
    ];

    public static IReadOnlyList<CommandDefinition> All { get; } = new[]
    {
        Entry("status", "git status", "查看工作区与暂存区状态", "基础", "Advance", 1, buildable: true, kind: CommandKind.Inspect),
        Entry("add", "git add <path>", "把文件改动加入暂存区", "提交", "Advance", 2, buildable: true, kind: CommandKind.AddPath, template: "git add {path}", parameters: PathParameter),
        Entry(
            "commit",
            "git commit -m \"type(scope): message\"",
            "把暂存内容提交到本地仓库",
            "提交",
            "Advance",
            3,
            buildable: true,
            kind: CommandKind.Commit,
            template: "git commit -m \"{type}{scope}: {message}\"",
            parameters: CommitParameters),
        Entry("log", "git log --oneline", "查看提交历史", "历史", "Advance", 4, buildable: true, kind: CommandKind.Inspect),
        Entry("diff", "git diff", "查看未暂存的改动", "历史", "Advance", 5, buildable: true, kind: CommandKind.Inspect),
        Entry("pull", "git pull <remote>", "拉取并合并远端分支", "远端", "Advance", 6, buildable: true, kind: CommandKind.Inspect, template: "git pull {remote}", parameters: RemoteParameter),
        Entry("push", "git push <remote>", "推送本地提交到远端", "远端", "Advance", 7, buildable: true, kind: CommandKind.Inspect, template: "git push {remote}", parameters: RemoteParameter),
        Entry("fetch", "git fetch <remote>", "拉取远端引用，不合并", "远端", "Advance", 8, buildable: true, kind: CommandKind.Inspect, template: "git fetch {remote}", parameters: RemoteParameter),
        Entry("switch", "git switch <branch>", "切换到另一个分支", "分支", "Advance", 9, buildable: true, kind: CommandKind.SwitchBranch, template: "git switch {branch}", parameters: BranchParameter),
        Entry("branch-list", "git branch", "列出本地分支", "分支", "Advance", 10, buildable: true, kind: CommandKind.Inspect),
        Entry("stash", "git stash", "暂存当前修改", "清理", "Advance", 11, buildable: true, kind: CommandKind.Inspect),
        Entry("stash-pop", "git stash pop", "恢复暂存的修改", "清理", "Advance", 12, buildable: true, kind: CommandKind.Inspect),
        Entry("merge", "git merge <branch>", "把另一个分支合并进来", "分支", "Advance", 13, buildable: true, kind: CommandKind.Inspect, template: "git merge {branch}", parameters: BranchParameter),
        Entry("reset-soft", "git reset --soft HEAD~1", "回退提交，保留工作区", "回退", "Rewrite", 14, buildable: true, kind: CommandKind.ResetSoft),
        Entry("clean", "git clean -fd", "删除未跟踪文件", "清理", "Erase", 15, buildable: true, kind: CommandKind.CleanUntracked),
        Entry("restore", "git restore <path>", "丢弃单个文件的修改", "回退", "Erase", 16, buildable: true, kind: CommandKind.RestorePath, template: "git restore {path}", parameters: PathParameter),
        Entry("reset-hard", "git reset --hard HEAD", "回退并丢弃工作区内容", "回退", "Erase", 17, buildable: true, kind: CommandKind.ResetHard),
        Entry("branch-delete", "git branch -D <name>", "删除本地分支，旧提交变悬空", "分支", "Rewrite", 18, buildable: true, kind: CommandKind.DeleteBranch, template: "git branch -D {branch}", parameters: BranchParameter),
        Entry("rebase", "git rebase <branch>", "变基，旧提交失去引用", "分支", "Rewrite", 19, buildable: true, kind: CommandKind.ResetSoft, template: "git rebase {branch}", parameters: BranchParameter),
        Entry("reset-mixed", "git reset --mixed HEAD~1", "回退提交与暂存区", "回退", "Rewrite", 20, buildable: true, kind: CommandKind.ResetSoft),
        Entry("branch-create", "git branch <name>", "创建分支", "分支", "Advance", 21, buildable: true, kind: CommandKind.Inspect, template: "git branch {name}", parameters: NameParameter),
        Entry("stash-drop", "git stash drop", "丢弃 stash，对象变悬空", "清理", "Rewrite", 22),
        Entry("tag", "git tag <name>", "在当前提交上创建标签", "标签", "Advance", 23, buildable: true, kind: CommandKind.Inspect, template: "git tag {name}", parameters: NameParameter),
        Entry("push-force", "git push --force", "强制推送，远端旧提交变悬空", "远端", "Rewrite", 24),
        Entry("reflog", "git reflog", "查看引用移动记录", "历史", "Advance", 25, buildable: true, kind: CommandKind.Inspect),
        Entry("show", "git show --stat HEAD", "查看最近一次提交的改动摘要", "历史", "Advance", 26, buildable: true, kind: CommandKind.Inspect),
        Entry("remote", "git remote -v", "列出远端地址", "远端", "Advance", 27, buildable: true, kind: CommandKind.Inspect),
        Entry("stash-list", "git stash list", "列出 stash 记录", "清理", "Advance", 28, buildable: true, kind: CommandKind.Inspect),
        Entry("config-list", "git config --list", "列出当前仓库的配置", "基础", "Advance", 29, buildable: true, kind: CommandKind.Inspect),
        Entry("amend", "git commit --amend --no-edit", "用新提交替换 HEAD，旧提交失去引用", "提交", "Rewrite", 8, buildable: true, kind: CommandKind.AmendCommit),
        Entry("reset-keep", "git reset --keep HEAD~1", "回退一次提交，保留未冲突的工作区", "回退", "Rewrite", 10, buildable: true, kind: CommandKind.ResetSoft),
        Entry("tag-delete", "git tag -d <name>", "删除本地标签，标签引用消失", "标签", "Rewrite", 32, buildable: true, kind: CommandKind.DeleteTag, template: "git tag -d {tag}", parameters: TagParameter),
        Entry("rebase-interactive", "git rebase -i HEAD~3", "交互式变基最近三次提交", "分支", "Rewrite", 9, buildable: true, kind: CommandKind.ResetSoft),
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
        string? template = null,
        CommandParameter[]? parameters = null) =>
        new()
        {
            Id = id,
            CommandText = command,
            Template = template ?? command,
            Description = description,
            Category = category,
            Verdict = verdict,
            UsageRank = usageRank,
            Buildable = buildable,
            Kind = kind,
            Parameters = parameters ?? [],
        };
}
