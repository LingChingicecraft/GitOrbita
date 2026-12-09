using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GitOrbita.Repository.Session;
using WorldlineApi = GitOrbita.Worldline.CSharpApi;
using WorldlineData = GitOrbita.Worldline.WorldData;

namespace GitOrbita.Desktop.Worldline;

public enum CommandKind
{
    Commit,
    AddPath,
    SwitchBranch,
    DeleteBranch,
    DeleteTag,
    AmendCommit,
    RestorePath,
    Inspect,
    ResetSoft,
    ResetHard,
    CleanUntracked,
    Checkout,
}

public sealed record CommandRequest(CommandKind Kind, string? BranchName = null);

public sealed record CommandClassification(
    CommandKind Kind,
    string Verdict,
    bool GuaranteesMonotonic,
    bool HoldingsMonotonic,
    string Detail);

public sealed record CommandSuggestion(
    CommandDefinition Definition,
    CommandRequest Request,
    string CommandText,
    string Description,
    string Verdict,
    string Detail,
    IReadOnlyList<string>? Options = null);

/// <summary>
/// Minimal C# adapter: build a symbolic world from the current repository,
/// apply one command's expected delta, and let the F# core classify it.
/// </summary>
public static class CommandClassifier
{
    private const int MaxCommits = 5000;

    public static async Task<CommandClassification> ClassifyAsync(
        string repositoryPath, CommandRequest request, CancellationToken ct = default)
    {
        var state = await ReadStateAsync(repositoryPath, ct);
        return ClassifyState(state, request);
    }

    public static async Task<IReadOnlyList<CommandSuggestion>> SuggestAsync(
        string repositoryPath, CancellationToken ct = default)
    {
        var state = await ReadStateAsync(repositoryPath, ct);
        var suggestions = new List<CommandSuggestion>();

        var parent = state.HeadAddress is not null &&
                     state.Parents.TryGetValue(state.HeadAddress, out var parents)
            ? parents.FirstOrDefault()
            : null;
        var branches = state.LocalBranches
            .Where(name => !string.Equals(name, state.HeadBranch, StringComparison.Ordinal))
            .ToArray();

        void Add(CommandDefinition definition, IReadOnlyList<string>? options = null)
        {
            var takesRefName = definition.SupportsBranchParameter ||
                               definition.Parameters.Any(parameter => parameter.Kind is CommandParameterKind.Tag or CommandParameterKind.RemoteBranch);
            var branch = takesRefName && options is { Count: > 0 }
                ? options[0]
                : null;
            var request = new CommandRequest(definition.Kind!.Value, branch);

            CommandClassification result;
            if (takesRefName && options is { Count: > 0 })
            {
                result = options
                    .Select(option => ClassifyState(
                        state,
                        new CommandRequest(definition.Kind!.Value, option)))
                    .OrderBy(classification => RiskRank(classification.Verdict))
                    .Last();
            }
            else
            {
                result = ClassifyState(state, request);
            }
            suggestions.Add(new CommandSuggestion(
                definition,
                request,
                definition.CommandText,
                definition.Description,
                result.Verdict,
                result.Detail,
                options));
        }

        foreach (var definition in CommandCatalog.Buildable)
        {
            if (definition.SupportsBranchParameter && branches.Length == 0)
            {
                continue;
            }

            if (definition.Parameters.Any(parameter => parameter.Kind == CommandParameterKind.Remote) &&
                state.Remotes.Count == 0)
            {
                continue;
            }

            if (definition.Parameters.Any(parameter => parameter.Kind == CommandParameterKind.Tag) &&
                state.Tags.Count == 0)
            {
                continue;
            }

            if (definition.Parameters.Any(parameter => parameter.Kind == CommandParameterKind.RemoteBranch) &&
                state.RemoteBranches.Count == 0)
            {
                continue;
            }

            if (definition.Id is "reset-soft" or "reset-mixed" or "rebase" or "rebase-interactive" or "reset-keep" &&
                string.IsNullOrWhiteSpace(parent))
            {
                continue;
            }

            if (definition.Id == "amend" && string.IsNullOrWhiteSpace(state.HeadAddress))
            {
                continue;
            }

            if (definition.Id == "reset-hard" && state.World.Worktree.Length == 0)
            {
                continue;
            }

            if (definition.Id == "restore" && state.World.Worktree.Length == 0)
            {
                continue;
            }

            var options = definition.SupportsBranchParameter
                ? branches
                : definition.SupportsPathParameter
                    ? state.WorktreePaths
                    : definition.Parameters.Any(parameter => parameter.Kind == CommandParameterKind.Remote)
                        ? state.Remotes
                        : definition.Parameters.Any(parameter => parameter.Kind == CommandParameterKind.Tag)
                            ? state.Tags
                            : definition.Parameters.Any(parameter => parameter.Kind == CommandParameterKind.RemoteBranch)
                                ? state.RemoteBranches
                                : null;

            Add(definition, options);
        }

        return suggestions;
    }

    private static int RiskRank(string verdict) => verdict switch
    {
        "Erase" => 2,
        "Rewrite" => 1,
        _ => 0,
    };
    private static CommandClassification ClassifyState(RepoState state, CommandRequest request)
    {
        var before = state.World;
        var after = Clone(before);
        string detail;

        switch (request.Kind)
        {
            case CommandKind.Commit:
                detail = ApplyCommit(after, state);
                break;

            case CommandKind.Inspect:
                detail = "只读/不改世界线模型中的 G/Rec";
                break;

            case CommandKind.RestorePath:
                after.Worktree = Array.Empty<string>();
                detail = "丢弃工作区内容（最小模型按整体处理）";
                break;

            case CommandKind.AddPath:
                detail = "git add 只改暂存区，不改变世界线模型中的 G/Rec";
                break;

            case CommandKind.SwitchBranch:
                detail = "切换分支不改变对象库与引用集合，世界线不变";
                break;

            case CommandKind.DeleteBranch:
                detail = ApplyDeleteBranch(after, request.BranchName);
                break;

            case CommandKind.DeleteTag:
                detail = ApplyDeleteTag(after, request.BranchName);
                break;

            case CommandKind.AmendCommit:
                detail = ApplyAmend(after, state);
                break;

            case CommandKind.ResetSoft:
                detail = ApplyReset(after, state, dropWorktree: false);
                break;

            case CommandKind.ResetHard:
                detail = ApplyReset(after, state, dropWorktree: true);
                break;

            case CommandKind.CleanUntracked:
                detail = ApplyClean(after, state);
                break;

            case CommandKind.Checkout:
                detail = "最小模型下 checkout 不改动世界线";
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(request));
        }

        var result = WorldlineApi.Classify(before, after);
        return new CommandClassification(
            request.Kind,
            result.Verdict,
            result.GuaranteesMonotonic,
            result.HoldingsMonotonic,
            detail);
    }

    private static string ApplyCommit(WorldlineData world, RepoState state)
    {
        var newCommit = "commit:new";
        var objects = world.Objects.ToHashSet(StringComparer.OrdinalIgnoreCase);
        objects.Add(newCommit);
        world.Objects = objects.OrderBy(x => x, StringComparer.Ordinal).ToArray();

        var parents = new Dictionary<string, string[]>(world.Parents, StringComparer.OrdinalIgnoreCase);
        var head = state.HeadAddress;
        parents[newCommit] = head is null ? Array.Empty<string>() : new[] { head };
        world.Parents = parents;

        MoveHead(world.Refs, state.HeadBranch, newCommit);
        return $"新增提交 {newCommit}，HEAD 指向它";
    }

    private static string ApplyAmend(WorldlineData world, RepoState state)
    {
        if (string.IsNullOrWhiteSpace(state.HeadAddress))
        {
            return "没有 HEAD，无法 amend";
        }

        var newCommit = "commit:amend";
        var objects = world.Objects.ToHashSet(StringComparer.OrdinalIgnoreCase);
        objects.Add(newCommit);
        world.Objects = objects.OrderBy(x => x, StringComparer.Ordinal).ToArray();

        var parents = new Dictionary<string, string[]>(world.Parents, StringComparer.OrdinalIgnoreCase);
        parents[newCommit] = parents.TryGetValue(state.HeadAddress, out var oldParents)
            ? oldParents
            : Array.Empty<string>();
        world.Parents = parents;

        MoveHead(world.Refs, state.HeadBranch, newCommit);
        return $"以 {newCommit} 替换 HEAD 提交，旧提交失去 HEAD 引用";
    }

    private static string ApplyDeleteTag(WorldlineData world, string? tagName)
    {
        if (string.IsNullOrWhiteSpace(tagName))
        {
            return "未指定标签，世界线不变";
        }

        var key = "refs/tags/" + tagName;
        if (!world.Refs.Remove(key))
        {
            return $"标签 {tagName} 不存在，世界线不变";
        }

        return $"删除标签 {tagName}，对象仍保留";
    }

    private static string ApplyDeleteBranch(WorldlineData world, string? branchName)
    {
        if (string.IsNullOrWhiteSpace(branchName) ||
            !world.Refs.Remove(branchName))
        {
            return $"分支 {branchName ?? "(未指定)"} 不存在，世界线不变";
        }

        return $"删除 ref {branchName}，对象仍保留";
    }

    private static string ApplyReset(WorldlineData world, RepoState state, bool dropWorktree)
    {
        if (string.IsNullOrWhiteSpace(state.HeadAddress))
        {
            return "没有 HEAD，无法 reset";
        }

        var parent = state.Parents.TryGetValue(state.HeadAddress, out var parents)
            ? parents.FirstOrDefault()
            : null;

        if (string.IsNullOrWhiteSpace(parent))
        {
            return "HEAD 没有父提交，世界线不变";
        }

        MoveHead(world.Refs, state.HeadBranch, parent);

        if (dropWorktree)
        {
            var before = world.Worktree.Length;
            world.Worktree = Array.Empty<string>();
            return before == 0
                ? "HEAD 回退到父提交；工作区干净"
                : $"HEAD 回退到父提交；丢弃 {before} 项工作区内容";
        }

        return "HEAD 回退到父提交；工作区内容保留";
    }

    private static string ApplyClean(WorldlineData world, RepoState state)
    {
        var untracked = state.UntrackedHashes;
        if (untracked.Count == 0)
        {
            return "没有未跟踪内容";
        }

        world.Worktree = world.Worktree
            .Where(item => !untracked.Contains(item))
            .ToArray();
        return $"删除 {untracked.Count} 项未跟踪内容";
    }

    private static void MoveHead(
        IDictionary<string, string> refs, string? headBranch, string target)
    {
        refs["HEAD"] = target;
        if (string.IsNullOrWhiteSpace(headBranch))
        {
            return;
        }

        var shortName = headBranch
            .Replace("refs/heads/", string.Empty)
            .Replace("refs/remotes/", string.Empty);
        foreach (var key in new[] { headBranch, shortName, "refs/heads/" + shortName })
        {
            if (refs.ContainsKey(key))
            {
                refs[key] = target;
            }
        }
    }

    private static WorldlineData Clone(WorldlineData source) =>
        new()
        {
            Objects = source.Objects.ToArray(),
            Refs = new Dictionary<string, string>(source.Refs, StringComparer.Ordinal),
            Parents = source.Parents.ToDictionary(
                pair => pair.Key,
                pair => pair.Value.ToArray(),
                StringComparer.OrdinalIgnoreCase),
            Worktree = source.Worktree.ToArray(),
        };

    private static async Task<RepoState> ReadStateAsync(
        string repositoryPath, CancellationToken ct)
    {
        var opened = await RepositorySessions.OpenAsync(repositoryPath, ct);
        if (!opened.Succeeded)
        {
            throw new InvalidOperationException(
                $"无法打开仓库：{opened.Error?.Kind}: {opened.Error?.Message}");
        }

        await using var session = opened.Session!;
        var snapshot = await session.ReadSnapshotAsync(ct);

        var refs = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(snapshot.HeadAddress))
        {
            refs["HEAD"] = snapshot.HeadAddress;
        }

        foreach (var branch in snapshot.LocalBranches.Concat(snapshot.RemoteBranches))
        {
            refs[branch.Name] = branch.Address;
        }

        foreach (var tag in snapshot.Tags)
        {
            refs["refs/tags/" + tag.Name] = tag.Address;
        }

        var objects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var parents = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);

        await foreach (var record in session.ReadCommitsAsync(
                           CommitOrder.TimeDescending, MaxCommits, ct))
        {
            objects.Add(record.Sha);
            parents[record.Sha] = record.Parents.ToArray();
        }

        var working = await session.ReadWorkingTreeAsync(ct);
        var untracked = working.UntrackedFiles
            .Select(file => "wt:untracked:" + file.Path)
            .ToHashSet(StringComparer.Ordinal);
        var unstaged = working.UnstagedFiles
            .Select(file => "wt:unstaged:" + file.Path)
            .ToHashSet(StringComparer.Ordinal);

        var headPaths = await session.ReadHeadTreePathsAsync(ct);
        var worktreePaths = working.UnstagedFiles
            .Select(file => file.Path)
            .Concat(working.UntrackedFiles.Select(file => file.Path))
            .Concat(headPaths)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();

        var world = new WorldlineData
        {
            Objects = objects.OrderBy(x => x, StringComparer.Ordinal).ToArray(),
            Refs = refs,
            Parents = parents,
            Worktree = untracked.Concat(unstaged).ToArray(),
        };

        return new RepoState(
            world,
            snapshot.HeadBranch,
            snapshot.HeadAddress,
            parents,
            untracked,
            snapshot.LocalBranches.Select(branch => branch.Name).ToArray(),
            worktreePaths,
            snapshot.Remotes.Select(remote => remote.Name).ToArray(),
            snapshot.Tags.Select(tag => tag.Name).ToArray(),
            snapshot.RemoteBranches
                .Select(branch => branch.Name)
                .Where(name => !name.EndsWith("/HEAD", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(name => name, StringComparer.Ordinal)
                .ToArray());
    }

    private sealed record RepoState(
        WorldlineData World,
        string? HeadBranch,
        string? HeadAddress,
        IReadOnlyDictionary<string, string[]> Parents,
        IReadOnlySet<string> UntrackedHashes,
        IReadOnlyList<string> LocalBranches,
        IReadOnlyList<string> WorktreePaths,
        IReadOnlyList<string> Remotes,
        IReadOnlyList<string> Tags,
        IReadOnlyList<string> RemoteBranches);
}
