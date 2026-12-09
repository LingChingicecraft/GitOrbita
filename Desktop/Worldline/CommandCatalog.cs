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

    private static readonly CommandParameter[] OldPathParameter =
    [
        new()
        {
            Id = "old",
            Label = "旧路径",
            Kind = CommandParameterKind.Path,
            Placeholder = "旧路径",
            Required = true,
        },
    ];

    private static readonly CommandParameter[] NewPathParameter =
    [
        new()
        {
            Id = "new",
            Label = "新路径",
            Kind = CommandParameterKind.Path,
            Placeholder = "新路径",
            Required = true,
        },
    ];
    private static readonly CommandParameter[] RemoteBranchParameter =
    [
        new()
        {
            Id = "branch",
            Label = "远端分支",
            Kind = CommandParameterKind.RemoteBranch,
            Required = true,
        },
    ];

    private static readonly CommandParameter[] MessageParameter =
    [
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

    private static readonly CommandParameter[] CommitParameter =
    [
        new()
        {
            Id = "commit",
            Label = "提交",
            Kind = CommandParameterKind.Text,
            Placeholder = "提交哈希/引用",
            Required = true,
            Pattern = "^[^\\s]+$",
            PatternError = "提交引用不能包含空白字符。",
        },
    ];

    private static readonly CommandParameter[] UrlParameter =
    [
        new()
        {
            Id = "url",
            Label = "地址",
            Kind = CommandParameterKind.Text,
            Placeholder = "URL",
            Required = true,
            Pattern = "^\\S+$",
            PatternError = "地址不能包含空白字符。",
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
        Entry("pull", "git pull <remote>", "拉取并合并远端分支", "远端", "Advance", 6, buildable: true, kind: CommandKind.PullMerge, template: "git pull {remote}", parameters: RemoteParameter),
        Entry("push", "git push <remote>", "推送本地提交到远端", "远端", "Advance", 7, buildable: true, kind: CommandKind.Inspect, template: "git push {remote}", parameters: RemoteParameter),
        Entry("fetch", "git fetch <remote>", "拉取远端引用，不合并", "远端", "Advance", 8, buildable: true, kind: CommandKind.Fetch, template: "git fetch {remote}", parameters: RemoteParameter),
        Entry("switch", "git switch <branch>", "切换到另一个分支", "分支", "Advance", 9, buildable: true, kind: CommandKind.SwitchBranch, template: "git switch {branch}", parameters: BranchParameter),
        Entry("branch-list", "git branch", "列出本地分支", "分支", "Advance", 10, buildable: true, kind: CommandKind.Inspect),
        Entry("stash", "git stash", "暂存当前修改", "清理", "Advance", 11, buildable: true, kind: CommandKind.Inspect),
        Entry("stash-pop", "git stash pop", "恢复 stash 并移除记录", "清理", "Advance", 12, buildable: true, kind: CommandKind.StashPop),
        Entry("merge", "git merge <branch>", "把另一个分支合并进来", "分支", "Advance", 13, buildable: true, kind: CommandKind.Inspect, template: "git merge {branch}", parameters: BranchParameter),
        Entry("reset-soft", "git reset --soft HEAD~1", "回退提交，保留工作区", "回退", "Rewrite", 14, buildable: true, kind: CommandKind.ResetSoft),
        Entry("clean", "git clean -fd", "删除未跟踪文件", "清理", "Erase", 15, buildable: true, kind: CommandKind.CleanUntracked),
        Entry("restore", "git restore <path>", "丢弃单个文件的修改", "回退", "Erase", 16, buildable: true, kind: CommandKind.RestorePath, template: "git restore {path}", parameters: PathParameter),
        Entry("reset-hard", "git reset --hard HEAD", "回退并丢弃工作区内容", "回退", "Erase", 17, buildable: true, kind: CommandKind.ResetHard),
        Entry("branch-delete", "git branch -D <name>", "删除本地分支，旧提交变悬空", "分支", "Rewrite", 18, buildable: true, kind: CommandKind.DeleteBranch, template: "git branch -D {branch}", parameters: BranchParameter),
        Entry("rebase", "git rebase <branch>", "变基，旧提交失去引用", "分支", "Rewrite", 19, buildable: true, kind: CommandKind.ResetSoft, template: "git rebase {branch}", parameters: BranchParameter),
        Entry("reset-mixed", "git reset --mixed HEAD~1", "回退提交与暂存区", "回退", "Rewrite", 20, buildable: true, kind: CommandKind.ResetMixed),
        Entry("branch-create", "git branch <name>", "创建分支", "分支", "Advance", 21, buildable: true, kind: CommandKind.Inspect, template: "git branch {name}", parameters: NameParameter),
        Entry("tag", "git tag <name>", "在当前提交上创建标签", "标签", "Advance", 23, buildable: true, kind: CommandKind.Inspect, template: "git tag {name}", parameters: NameParameter),
        Entry("push-force", "git push --force <remote>", "强制推送，远端旧提交变悬空", "远端", "Rewrite", 24, buildable: true, kind: CommandKind.PushForce, template: "git push --force {remote}", parameters: RemoteParameter),
        Entry("reflog", "git reflog", "查看引用移动记录", "历史", "Advance", 25, buildable: true, kind: CommandKind.Inspect),
        Entry("show", "git show --stat HEAD", "查看最近一次提交的改动摘要", "历史", "Advance", 26, buildable: true, kind: CommandKind.Inspect),
        Entry("remote", "git remote -v", "列出远端地址", "远端", "Advance", 27, buildable: true, kind: CommandKind.Inspect),
        Entry("stash-list", "git stash list", "列出 stash 记录", "清理", "Advance", 28, buildable: true, kind: CommandKind.Inspect),
        Entry("config-list", "git config --list", "列出当前仓库的配置", "基础", "Advance", 29, buildable: true, kind: CommandKind.Inspect),
        Entry("branch-delete-remote", "git branch -Dr <branch>", "删除远端跟踪分支，旧提交可能失去保证", "分支", "Rewrite", 10, buildable: true, kind: CommandKind.DeleteBranch, template: "git branch -Dr {branch}", parameters: RemoteBranchParameter),
        Entry("commit-am", "git commit -am \"message\"", "暂存并提交已跟踪文件的修改", "提交", "Advance", 34, buildable: true, kind: CommandKind.Commit, template: "git commit -am \"{message}\"", parameters: MessageParameter),
        Entry("switch-create", "git switch -c <name>", "创建并切换到新分支", "分支", "Advance", 35, buildable: true, kind: CommandKind.SwitchBranch, template: "git switch -c {name}", parameters: NameParameter),
        Entry("checkout", "git checkout <branch>", "切换到另一个分支（旧写法）", "分支", "Advance", 36, buildable: true, kind: CommandKind.SwitchBranch, template: "git checkout {branch}", parameters: BranchParameter),
        Entry("cherry-pick", "git cherry-pick <commit>", "把某个提交复制到当前分支", "分支", "Advance", 37, buildable: true, kind: CommandKind.Inspect, template: "git cherry-pick {commit}", parameters: CommitParameter),
        Entry("revert", "git revert <commit>", "生成一个反向提交来撤销改动", "回退", "Advance", 38, buildable: true, kind: CommandKind.Inspect, template: "git revert {commit}", parameters: CommitParameter),
        Entry("restore-staged", "git restore --staged <path>", "把文件移出暂存区，保留工作区", "回退", "Advance", 39, buildable: true, kind: CommandKind.UnstagePath, template: "git restore --staged {path}", parameters: PathParameter),
        Entry("reset-unstage", "git reset <path>", "取消暂存，保留工作区修改", "回退", "Advance", 40, buildable: true, kind: CommandKind.UnstagePath, template: "git reset {path}", parameters: PathParameter),
        Entry("fetch-prune", "git fetch --prune <remote>", "拉取并清理已删除的远端引用", "远端", "Advance", 41, buildable: true, kind: CommandKind.PruneRefs, template: "git fetch --prune {remote}", parameters: RemoteParameter),
        Entry("pull-rebase", "git pull --rebase <remote>", "拉取远端并变基当前分支", "远端", "Advance", 42, buildable: true, kind: CommandKind.Inspect, template: "git pull --rebase {remote}", parameters: RemoteParameter),
        Entry("clean-fdx", "git clean -fdx", "删除未跟踪文件和被忽略文件", "清理", "Erase", 43, buildable: true, kind: CommandKind.CleanUntracked),
        Entry("tag-annotated", "git tag -a <name> -m \"message\"", "创建带注释的标签", "标签", "Advance", 44, buildable: true, kind: CommandKind.Inspect, template: "git tag -a {name} -m \"{message}\"", parameters: [.. NameParameter, .. MessageParameter]),
        Entry("remote-add", "git remote add <name> <url>", "添加一个远端", "远端", "Advance", 45, buildable: true, kind: CommandKind.Inspect, template: "git remote add {name} {url}", parameters: [.. NameParameter, .. UrlParameter]),
        Entry("diff-staged", "git diff --staged", "查看已暂存但未提交的改动", "历史", "Advance", 46, buildable: true, kind: CommandKind.Inspect),
        Entry("log-graph", "git log --graph --oneline --all", "图形化查看所有分支历史", "历史", "Advance", 47, buildable: true, kind: CommandKind.Inspect),
        Entry("blame", "git blame <path>", "查看文件每一行的最后修改者", "历史", "Advance", 48, buildable: true, kind: CommandKind.Inspect, template: "git blame {path}", parameters: PathParameter),
        Entry("fsck", "git fsck", "检查对象库完整性", "基础", "Advance", 49, buildable: true, kind: CommandKind.Inspect),
        Entry("show-ref", "git show-ref", "列出所有引用及其对象", "基础", "Advance", 50, buildable: true, kind: CommandKind.Inspect),
        Entry("shortlog", "git shortlog -sn", "按作者统计提交数", "历史", "Advance", 51, buildable: true, kind: CommandKind.Inspect),
        Entry("describe", "git describe --tags", "用最近的标签描述当前提交", "标签", "Advance", 52, buildable: true, kind: CommandKind.Inspect),
        Entry("bisect", "git bisect start", "开始二分查找问题提交", "调试", "Advance", 53, buildable: true, kind: CommandKind.Inspect),
        Entry("push-force-lease", "git push --force-with-lease <remote>", "安全强制推送，远端旧提交可能悬空", "远端", "Rewrite", 54, buildable: true, kind: CommandKind.PushForce, template: "git push --force-with-lease {remote}", parameters: RemoteParameter),
        Entry("gc", "git gc", "压缩对象库并清理不可达对象", "维护", "Erase", 55),
        Entry("worktree-list", "git worktree list", "列出所有工作树", "维护", "Advance", 56, buildable: true, kind: CommandKind.Inspect),
        Entry("stash-drop", "git stash drop", "丢弃 stash，旧提交可能悬空", "清理", "Rewrite", 57, buildable: true, kind: CommandKind.StashDrop),
        Entry("push-tags", "git push --tags", "推送所有标签", "远端", "Advance", 58, buildable: true, kind: CommandKind.Inspect),
        Entry("add-p", "git add -p", "交互式选择要暂存的片段", "提交", "Advance", 59, buildable: true, kind: CommandKind.Inspect),
        Entry("add-all", "git add -A", "暂存所有改动（含删除）", "提交", "Advance", 60, buildable: true, kind: CommandKind.AddPath),
        Entry("add-update", "git add -u", "只暂存已跟踪文件的修改", "提交", "Advance", 61, buildable: true, kind: CommandKind.AddPath),
        Entry("rm-cached", "git rm --cached <path>", "从索引移除但保留工作区文件", "提交", "Advance", 62, buildable: true, kind: CommandKind.UnstagePath, template: "git rm --cached {path}", parameters: PathParameter),
        Entry("diff-cached", "git diff --cached", "查看已暂存的改动", "历史", "Advance", 63, buildable: true, kind: CommandKind.Inspect),
        Entry("status-short", "git status --short", "用短格式查看状态", "基础", "Advance", 64, buildable: true, kind: CommandKind.Inspect),
        Entry("fetch-all", "git fetch --all", "拉取所有远端", "远端", "Advance", 65, buildable: true, kind: CommandKind.Fetch),
        Entry("pull-ff-only", "git pull --ff-only <remote>", "只做快进合并", "远端", "Advance", 66, buildable: true, kind: CommandKind.Inspect, template: "git pull --ff-only {remote}", parameters: RemoteParameter),
        Entry("remote-remove", "git remote remove <name>", "移除一个远端配置", "远端", "Advance", 67, buildable: true, kind: CommandKind.RemoveRemote, template: "git remote remove {name}", parameters: NameParameter),
        Entry("remote-set-url", "git remote set-url <name> <url>", "修改远端地址", "远端", "Advance", 68, buildable: true, kind: CommandKind.Inspect, template: "git remote set-url {name} {url}", parameters: [.. NameParameter, .. UrlParameter]),
        Entry("ls-remote", "git ls-remote <remote>", "列出远端引用", "远端", "Advance", 69, buildable: true, kind: CommandKind.Inspect, template: "git ls-remote {remote}", parameters: RemoteParameter),
        Entry("remote-prune", "git remote prune <remote>", "清理远端已删除的跟踪分支", "远端", "Advance", 70, buildable: true, kind: CommandKind.PruneRefs, template: "git remote prune {remote}", parameters: RemoteParameter),
        Entry("stash-push", "git stash push -m \"message\"", "带说明地暂存当前修改", "清理", "Advance", 71, buildable: true, kind: CommandKind.Inspect, template: "git stash push -m \"{message}\"", parameters: MessageParameter),
        Entry("stash-apply", "git stash apply", "恢复 stash 但保留记录", "清理", "Advance", 72, buildable: true, kind: CommandKind.StashApply),
        Entry("stash-show", "git stash show -p", "查看 stash 的具体改动", "清理", "Advance", 73, buildable: true, kind: CommandKind.Inspect),
        Entry("checkout-path", "git checkout <commit> -- <path>", "从某个提交取回单个文件", "回退", "Erase", 74, buildable: true, kind: CommandKind.RestorePath, template: "git checkout {commit} -- {path}", parameters: [.. CommitParameter, .. PathParameter]),
        Entry("restore-source", "git restore --source <commit> <path>", "从指定提交恢复文件", "回退", "Erase", 75, buildable: true, kind: CommandKind.RestorePath, template: "git restore --source {commit} {path}", parameters: [.. CommitParameter, .. PathParameter]),
        Entry("diff-path", "git diff <path>", "查看单个文件的改动", "历史", "Advance", 76, buildable: true, kind: CommandKind.Inspect, template: "git diff {path}", parameters: PathParameter),
        Entry("log-path", "git log --oneline -- <path>", "查看单个文件的提交历史", "历史", "Advance", 77, buildable: true, kind: CommandKind.Inspect, template: "git log --oneline -- {path}", parameters: PathParameter),
        Entry("rm", "git rm <path>", "删除文件并暂存删除", "提交", "Erase", 78, buildable: true, kind: CommandKind.RemovePath, template: "git rm {path}", parameters: PathParameter),
        Entry("mv", "git mv <old> <new>", "移动或重命名文件", "提交", "Rewrite", 79, buildable: true, kind: CommandKind.MovePath, template: "git mv {old} {new}", parameters: [.. OldPathParameter, .. NewPathParameter]),
        Entry("stash-clear", "git stash clear", "清空所有 stash 记录", "清理", "Erase", 80, buildable: true, kind: CommandKind.StashDrop),
        Entry("amend", "git commit --amend --no-edit", "用新提交替换 HEAD，旧提交失去引用", "提交", "Rewrite", 8, buildable: true, kind: CommandKind.AmendCommit),
        Entry("reset-keep", "git reset --keep HEAD~1", "回退一次提交，保留未冲突的工作区", "回退", "Rewrite", 10, buildable: true, kind: CommandKind.ResetMixed),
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
