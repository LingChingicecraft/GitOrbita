using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GitOrbita.Repository.Session;
using GitOrbita.Desktop.History;
using WorldlineApi = GitOrbita.Worldline.CSharpApi;
using WorldlineSnapshot = GitOrbita.Worldline.WorldSnapshot;
using WorldlineData = GitOrbita.Worldline.WorldData;

namespace GitOrbita.Desktop.Worldline;

public enum CommandKind
{
    Commit,
    AddPath,
    UnstagePath,
    SwitchBranch,
    DeleteBranch,
    RemovePath,
    MovePath,
    PullMerge,
    Fetch,
    DeleteTag,
    AmendCommit,
    RestorePath,
    Inspect,
    ResetSoft,
    ResetMixed,
    ResetHard,
    StashDrop,
    StashPop,
    StashApply,
    PruneRefs,
    RemoveRemote,
    PushForce,
    CleanUntracked,
    Checkout,
}

public sealed record CommandRequest(
    CommandKind Kind,
    string? BranchName = null,
    string? RemoteName = null,
    string? Path = null,
    string? NewPath = null);

public sealed record CommandClassification(
    CommandKind Kind,
    string Verdict,
    bool GuaranteesMonotonic,
    bool HoldingsMonotonic,
    string Detail,
    string Cause,
    string Witness,
    bool ModelComplete);

public sealed record CommandSuggestion(
    CommandDefinition Definition,
    CommandRequest Request,
    string CommandText,
    string Description,
    string Verdict,
    string Detail,
    string Cause,
    string Witness,
    bool ModelComplete,
    IReadOnlyList<string>? Options = null);

/// <summary>
/// Minimal C# adapter: build a symbolic world from the current repository,
/// apply one command's expected delta, and let the F# core classify it.
/// </summary>
public static class CommandClassifier
{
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

        // D32：同一次 SuggestAsync 内，按命令语义归一化请求后缓存分类结果。
        // 多个定义共享分支/路径/远端选项，或者命令根本不使用选项值时，
        // 没有必要重复 Clone + 分类。缓存只在本次 state 上有效。
        var classificationCache = new Dictionary<CommandRequest, CommandClassification>();

        CommandClassification ClassifyCached(CommandRequest request)
        {
            // 归一化后的 key 只保留该 Kind 实际读取的字段。
            // 第一次命中时真正分类，后续相同语义的选项/定义直接复用结果。
            var key = ClassificationKey(request);
            if (!classificationCache.TryGetValue(key, out var cached))
            {
                cached = ClassifyState(state, request);
                classificationCache[key] = cached;
            }

            return cached;
        }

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
            var takesRemote = definition.Parameters.Any(parameter => parameter.Kind == CommandParameterKind.Remote);
            var takesPath = definition.SupportsPathParameter;
            var branch = takesRefName && options is { Count: > 0 } ? options[0] : null;
            var remote = takesRemote && options is { Count: > 0 } ? options[0] : null;
            var path = takesPath && options is { Count: > 0 } ? options[0] : null;
            var newPath = definition.Kind == CommandKind.MovePath && options is { Count: > 1 }
                ? options[1]
                : null;
            var request = new CommandRequest(definition.Kind!.Value, branch, remote, path, newPath);

            CommandClassification result;
            if ((takesRefName || takesRemote || takesPath) && options is { Count: > 0 })
            {
                result = options
                    .Select(option => ClassifyCached(
                        new CommandRequest(
                            definition.Kind!.Value,
                            takesRefName ? option : branch,
                            takesRemote ? option : remote,
                            takesPath ? option : path,
                            definition.Kind == CommandKind.MovePath && options.Count > 1
                                ? options[1]
                                : newPath)))
                    .OrderBy(classification => RiskRank(classification.Verdict))
                    .Last();
            }
            else
            {
                result = ClassifyCached(request);
            }
            suggestions.Add(new CommandSuggestion(
                definition,
                request,
                definition.CommandText,
                definition.Description,
                result.Verdict,
                result.Detail,
                result.Cause,
                result.Witness,
                result.ModelComplete,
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

            if (definition.Id == "reset-hard" &&
                state.World.Worktree.Length == 0 &&
                state.World.Index.Length == 0)
            {
                continue;
            }

            if (definition.Id == "restore" && state.World.Worktree.Length == 0)
            {
                continue;
            }

            if (definition.Kind == CommandKind.UnstagePath && state.IndexPaths.Count == 0)
            {
                continue;
            }

            if (definition.Kind is CommandKind.StashDrop or CommandKind.StashPop or CommandKind.StashApply &&
                state.StashCount == 0)
            {
                continue;
            }

            var options = definition.SupportsBranchParameter
                ? branches
                : definition.SupportsPathParameter
                    ? (definition.Kind == CommandKind.UnstagePath
                        ? state.IndexPaths
                        : state.WorktreePaths)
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

    /// <summary>
    /// 归一化 CommandRequest，只保留该 CommandKind 实际会读取的字段。
    ///
    /// 说明：
    /// - Inspect / SwitchBranch / Commit / Reset* / Stash* 等不使用参数值，
    ///   因此所有选项（甚至不同命令定义）归一化到同一个 key，只分类一次；
    /// - 路径类命令保留 Path；MovePath 还保留 NewPath；
    /// - 分支/标签类保留 BranchName；远端类保留 RemoteName。
    ///
    /// 该归一化是选项去重的基础：同一 key 的 ClassifyState 输出完全一致。
    /// </summary>
    private static CommandRequest ClassificationKey(CommandRequest request) =>
        request.Kind switch
        {
            CommandKind.AddPath or CommandKind.UnstagePath or
            CommandKind.RestorePath or CommandKind.RemovePath =>
                new CommandRequest(request.Kind, Path: request.Path),

            CommandKind.MovePath =>
                new CommandRequest(request.Kind, Path: request.Path, NewPath: request.NewPath),

            CommandKind.DeleteBranch or CommandKind.DeleteTag =>
                new CommandRequest(request.Kind, BranchName: request.BranchName),

            CommandKind.PullMerge or CommandKind.Fetch or CommandKind.PushForce or
            CommandKind.PruneRefs or CommandKind.RemoveRemote =>
                new CommandRequest(request.Kind, RemoteName: request.RemoteName),

            _ => new CommandRequest(request.Kind),
        };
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
                detail = ApplyRestorePath(after, state, request.Path);
                break;

            case CommandKind.AddPath:
                detail = ApplyAddPath(after, state, request.Path);
                break;

            case CommandKind.UnstagePath:
                detail = ApplyUnstagePath(after, state, request.Path);
                break;

            case CommandKind.SwitchBranch:
                detail = "切换分支不改变对象库与引用集合，世界线不变";
                break;

            case CommandKind.DeleteBranch:
                detail = ApplyDeleteBranch(after, request.BranchName);
                break;

            case CommandKind.RemovePath:
                detail = ApplyRemovePath(after, request.Path);
                break;

            case CommandKind.MovePath:
                detail = ApplyMovePath(after, request.Path, request.NewPath);
                break;

            case CommandKind.PullMerge:
                detail = ApplyPullMerge(after, state, request.RemoteName);
                break;

            case CommandKind.Fetch:
                detail = ApplyFetch(after, state, request.RemoteName);
                break;

            case CommandKind.DeleteTag:
                detail = ApplyDeleteTag(after, request.BranchName);
                break;

            case CommandKind.AmendCommit:
                detail = ApplyAmend(after, state);
                break;

            case CommandKind.ResetSoft:
                detail = ApplyReset(after, state, dropWorktree: false, dropIndex: false);
                break;

            case CommandKind.ResetMixed:
                detail = ApplyReset(after, state, dropWorktree: false, dropIndex: true);
                break;

            case CommandKind.ResetHard:
                detail = ApplyReset(after, state, dropWorktree: true, dropIndex: true);
                break;

            case CommandKind.PushForce:
                detail = ApplyPushForce(after, state, request.RemoteName);
                break;

            case CommandKind.StashDrop:
                detail = ApplyDropStash(after);
                break;

            case CommandKind.StashPop:
                detail = ApplyPopStash(after);
                break;

            case CommandKind.StashApply:
                detail = ApplyStashContent(after);
                break;

            case CommandKind.PruneRefs:
                detail = ApplyPruneRefs(after, state, request.RemoteName);
                break;

            case CommandKind.RemoveRemote:
                detail = ApplyRemoveRemote(after, state, request.RemoteName);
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

        // after 是 copy-on-write 的轻量副本；未改字段与 before 共享引用，
        // 因此 F# 侧可以按引用复用 before 的集合，而不是每次完整 ToWorld。
        var result = WorldlineApi.ClassifyPrepared(state.PreparedWorld, after);
        var changedRefs = before.Refs.Keys
            .Union(after.Refs.Keys, StringComparer.Ordinal)
            .Where(key =>
                !before.Refs.TryGetValue(key, out var beforeValue) ||
                !after.Refs.TryGetValue(key, out var afterValue) ||
                !string.Equals(beforeValue, afterValue, StringComparison.Ordinal))
            .OrderBy(key => key, StringComparer.Ordinal)
            .ToArray();
        var lostWorktree = before.Worktree.Except(after.Worktree, StringComparer.Ordinal).Count();
        var lostIndex = before.Index.Except(after.Index, StringComparer.Ordinal).Count();
        var lostStash = before.Stash.Except(after.Stash, StringComparer.Ordinal).Count();
        var addedWorktree = after.Worktree.Except(before.Worktree, StringComparer.Ordinal).Count();
        var addedIndex = after.Index.Except(before.Index, StringComparer.Ordinal).Count();
        var cause = result.Verdict switch
        {
            "Erase" when lostWorktree > 0 => "WorktreeContentLost",
            "Erase" when lostIndex > 0 => "IndexContentLost",
            "Erase" when lostStash > 0 => "StashContentLost",
            "Erase" => "HoldingsLost",
            "Rewrite" when changedRefs.Length > 0 => "RefGuaranteeChanged",
            "Rewrite" when lostIndex > 0 => "IndexGuaranteeLost",
            "Rewrite" => "GuaranteeLost",
            _ when changedRefs.Length > 0 || addedWorktree > 0 || addedIndex > 0 => "WorldExtended",
            _ => "NoWorldChange",
        };
        var witnessParts = new List<string>();
        if (changedRefs.Length > 0)
        {
            witnessParts.Add("refs=" + string.Join(",", changedRefs.Take(5)));
        }

        if (lostWorktree + lostIndex + lostStash > 0)
        {
            witnessParts.Add($"lostWorktree={lostWorktree},lostIndex={lostIndex},lostStash={lostStash}");
        }

        if (addedWorktree + addedIndex > 0)
        {
            witnessParts.Add($"addedWorktree={addedWorktree},addedIndex={addedIndex}");
        }

        var witness = witnessParts.Count == 0 ? "no world delta" : string.Join("; ", witnessParts);
        return new CommandClassification(
            request.Kind,
            result.Verdict,
            result.GuaranteesMonotonic,
            result.HoldingsMonotonic,
            detail,
            cause,
            witness,
            state.ContentsComplete);
    }

    private static string ApplyCommit(WorldlineData world, RepoState state)
    {
        var newCommit = "commit:new";
        var contentStore = world.ContentStore.ToHashSet(StringComparer.OrdinalIgnoreCase);
        contentStore.Add(newCommit);
        world.ContentStore = contentStore.OrderBy(x => x, StringComparer.Ordinal).ToArray();

        var parents = new Dictionary<string, string[]>(world.Parents, StringComparer.OrdinalIgnoreCase);
        var head = state.HeadAddress;
        parents[newCommit] = head is null ? Array.Empty<string>() : new[] { head };
        world.Parents = parents;

        AddIndexContents(world);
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
        var contentStore = world.ContentStore.ToHashSet(StringComparer.OrdinalIgnoreCase);
        contentStore.Add(newCommit);
        world.ContentStore = contentStore.OrderBy(x => x, StringComparer.Ordinal).ToArray();

        var parents = new Dictionary<string, string[]>(world.Parents, StringComparer.OrdinalIgnoreCase);
        parents[newCommit] = parents.TryGetValue(state.HeadAddress, out var oldParents)
            ? oldParents
            : Array.Empty<string>();
        world.Parents = parents;

        AddIndexContents(world);
        MoveHead(world.Refs, state.HeadBranch, newCommit);
        return $"以 {newCommit} 替换 HEAD 提交，旧提交失去 HEAD 引用";
    }

    private static void AddIndexContents(WorldlineData world)
    {
        var hashes = world.Index
            .Select(TokenHash)
            .Where(hash => !string.IsNullOrEmpty(hash) && !string.Equals(hash, "deleted", StringComparison.Ordinal))
            .Select(hash => hash!)
            .ToArray();
        if (hashes.Length > 0)
        {
            world.Contents = world.Contents
                .Union(hashes, StringComparer.OrdinalIgnoreCase)
                .OrderBy(item => item, StringComparer.Ordinal)
                .ToArray();
        }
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

    private static string ApplyReset(
        WorldlineData world,
        RepoState state,
        bool dropWorktree,
        bool dropIndex)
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

        var worktreeBefore = world.Worktree.Length;
        var indexBefore = world.Index.Length;
        if (dropWorktree)
        {
            world.Worktree = Array.Empty<string>();
        }

        if (dropIndex && !dropWorktree)
        {
            world.Worktree = world.Worktree
                .Union(world.Index, StringComparer.Ordinal)
                .OrderBy(item => item, StringComparer.Ordinal)
                .ToArray();
            world.Index = Array.Empty<string>();
        }
        else if (dropIndex)
        {
            world.Index = Array.Empty<string>();
        }

        if (!dropWorktree && !dropIndex)
        {
            return "HEAD 回退到父提交；工作区与索引内容保留";
        }

        if (dropWorktree && dropIndex)
        {
            return $"HEAD 回退到父提交；丢弃 {worktreeBefore} 项工作区内容、{indexBefore} 项索引内容";
        }

        if (dropWorktree)
        {
            return $"HEAD 回退到父提交；丢弃 {worktreeBefore} 项工作区内容，索引保留";
        }

        return $"HEAD 回退到父提交；丢弃 {indexBefore} 项索引内容，工作区保留";
    }

    private static string ApplyClean(WorldlineData world, RepoState state)
    {
        var untracked = state.UntrackedPaths;
        if (untracked.Count == 0)
        {
            return "没有未跟踪内容";
        }

        var before = world.Worktree.Length;
        world.Worktree = world.Worktree
            .Where(item => !untracked.Contains(TokenPath(item) ?? string.Empty))
            .ToArray();
        return $"删除 {before - world.Worktree.Length} 项未跟踪内容";
    }

    private static string ApplyAddPath(WorldlineData world, RepoState state, string? path)
    {
        var staged = world.Worktree
            .Where(token => MatchesPath(token, path))
            .ToArray();
        if (staged.Length == 0)
        {
            return $"路径 {path ?? "(全部)"} 没有可暂存内容";
        }

        world.Index = world.Index
            .Union(staged, StringComparer.Ordinal)
            .OrderBy(item => item, StringComparer.Ordinal)
            .ToArray();
        return $"把 {staged.Length} 项工作区内容加入索引";
    }

    private static string ApplyUnstagePath(WorldlineData world, RepoState state, string? path)
    {
        var before = world.Index.Length;
        var moved = world.Index
            .Where(token => MatchesPath(token, path))
            .ToArray();
        world.Index = world.Index
            .Where(token => !MatchesPath(token, path))
            .ToArray();
        world.Worktree = world.Worktree
            .Union(moved, StringComparer.Ordinal)
            .OrderBy(item => item, StringComparer.Ordinal)
            .ToArray();
        return before == world.Index.Length
            ? $"路径 {path ?? "(全部)"} 不在索引中"
            : $"从索引移除 {before - world.Index.Length} 项内容，内容仍由工作区持有";
    }

    private static string ApplyRestorePath(WorldlineData world, RepoState state, string? path)
    {
        var before = world.Worktree.Length;
        world.Worktree = world.Worktree
            .Where(token => !MatchesPath(token, path))
            .ToArray();
        return before == world.Worktree.Length
            ? $"路径 {path ?? "(全部)"} 没有工作区内容"
            : $"丢弃 {before - world.Worktree.Length} 项工作区内容";
    }

    private static string ApplyDropStash(WorldlineData world)
    {
        if (!world.Refs.Remove("refs/stash"))
        {
            return "没有 stash，世界线不变";
        }

        world.Stash = Array.Empty<string>();
        return "移除 refs/stash 与 stash 内容引用，对象仍保留";
    }

    private static string ApplyPopStash(WorldlineData world)
    {
        if (!world.Refs.Remove("refs/stash"))
        {
            return "没有 stash，世界线不变";
        }

        world.Worktree = world.Worktree
            .Union(world.Stash, StringComparer.Ordinal)
            .OrderBy(item => item, StringComparer.Ordinal)
            .ToArray();
        world.Stash = Array.Empty<string>();
        return "恢复 stash 内容到工作区，移出 refs/stash";
    }

    private static string ApplyStashContent(WorldlineData world)
    {
        if (!world.Refs.ContainsKey("refs/stash"))
        {
            return "没有 stash，世界线不变";
        }

        world.Worktree = world.Worktree
            .Union(world.Stash, StringComparer.Ordinal)
            .OrderBy(item => item, StringComparer.Ordinal)
            .ToArray();
        return "把 stash 内容复制到工作区，保留 stash 引用";
    }

    private static string ApplyMovePath(WorldlineData world, string? oldPath, string? newPath)
    {
        if (string.IsNullOrWhiteSpace(oldPath) || string.IsNullOrWhiteSpace(newPath))
        {
            return "旧路径或新路径为空，世界线不变";
        }

        static string Move(string token, string oldPrefix, string newPrefix) =>
            token.StartsWith(oldPrefix + "@", StringComparison.Ordinal)
                ? newPrefix + token[oldPrefix.Length..]
                : token;

        var movedWorktree = world.Worktree
            .Where(token => MatchesPath(token, oldPath))
            .Select(token => Move(token, oldPath, newPath))
            .ToArray();
        var movedIndex = world.Index
            .Where(token => MatchesPath(token, oldPath))
            .Select(token => Move(token, oldPath, newPath))
            .ToArray();

        world.Worktree = world.Worktree
            .Where(token => !MatchesPath(token, oldPath))
            .Concat(movedWorktree)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(item => item, StringComparer.Ordinal)
            .ToArray();
        world.Index = world.Index
            .Where(token => !MatchesPath(token, oldPath))
            .Concat(movedIndex)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(item => item, StringComparer.Ordinal)
            .ToArray();

        return movedWorktree.Length + movedIndex.Length == 0
            ? $"路径 {oldPath} 没有可移动内容"
            : $"把 {oldPath} 的 {movedWorktree.Length + movedIndex.Length} 项内容移动到 {newPath}";
    }

    private static string ApplyRemovePath(WorldlineData world, string? path)
    {
        var before = world.Worktree.Length + world.Index.Length;
        world.Worktree = world.Worktree
            .Where(token => !MatchesPath(token, path))
            .ToArray();
        world.Index = world.Index
            .Where(token => !MatchesPath(token, path))
            .ToArray();
        var removed = before - (world.Worktree.Length + world.Index.Length);
        return removed == 0
            ? $"路径 {path ?? "(全部)"} 没有工作区/索引内容"
            : $"删除 {removed} 项路径内容，对象仍保留";
    }

    private static string ApplyPruneRefs(WorldlineData world, RepoState state, string? remote)
    {
        if (string.IsNullOrWhiteSpace(remote))
        {
            return "未指定远端";
        }

        var keep = state.RemoteRefs.Keys.ToHashSet(StringComparer.Ordinal);
        var stale = world.Refs.Keys
            .Where(key => key.StartsWith(remote + "/", StringComparison.Ordinal) && !keep.Contains(key))
            .ToArray();
        foreach (var key in stale)
        {
            world.Refs.Remove(key);
        }

        return stale.Length == 0
            ? $"远端 {remote} 没有失效跟踪引用"
            : $"删除 {stale.Length} 个失效远端跟踪引用";
    }

    private static string ApplyRemoveRemote(WorldlineData world, RepoState state, string? remote)
    {
        if (string.IsNullOrWhiteSpace(remote))
        {
            return "未指定远端";
        }

        var keys = world.Refs.Keys
            .Where(key => key.StartsWith(remote + "/", StringComparison.Ordinal))
            .ToArray();
        foreach (var key in keys)
        {
            world.Refs.Remove(key);
        }

        return keys.Length == 0
            ? $"远端 {remote} 没有跟踪引用"
            : $"移除远端 {remote} 的 {keys.Length} 个跟踪引用，对象仍保留";
    }

    private static string ApplyFetch(WorldlineData world, RepoState state, string? remote)
    {
        var candidates = state.RemoteRefs
            .Where(pair => string.IsNullOrWhiteSpace(remote) || pair.Key.StartsWith(remote + "/", StringComparison.Ordinal))
            .ToArray();
        if (candidates.Length == 0)
        {
            return "没有可拉取的远端引用";
        }

        var refsAdded = 0;
        var contentAdded = 0;
        var refs = new Dictionary<string, string>(world.Refs, StringComparer.Ordinal);
        var contentStore = world.ContentStore.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, address) in candidates)
        {
            if (!refs.ContainsKey(name))
            {
                refs[name] = address;
                refsAdded++;
            }

            if (contentStore.Add(address))
            {
                contentAdded++;
            }
        }

        world.Refs = refs;
        world.ContentStore = contentStore.OrderBy(item => item, StringComparer.Ordinal).ToArray();
        return $"远端引用 {candidates.Length} 个；新增 {refsAdded} 个引用、{contentAdded} 项内容";
    }

    private static string ApplyPullMerge(WorldlineData world, RepoState state, string? remote)
    {
        if (string.IsNullOrWhiteSpace(remote) ||
            string.IsNullOrWhiteSpace(state.HeadBranch) ||
            string.IsNullOrWhiteSpace(state.HeadAddress))
        {
            return "没有可拉取的远端分支";
        }

        var key = remote + "/" + state.HeadBranch;
        if (!world.Refs.TryGetValue(key, out var remoteTip))
        {
            return $"远端引用 {key} 不存在";
        }

        if (remoteTip == state.HeadAddress)
        {
            return $"远端引用 {key} 已与 HEAD 同步";
        }

        var merge = "commit:pull";
        var contentStore = world.ContentStore.ToHashSet(StringComparer.OrdinalIgnoreCase);
        contentStore.Add(merge);
        world.ContentStore = contentStore.OrderBy(item => item, StringComparer.Ordinal).ToArray();

        var parents = new Dictionary<string, string[]>(world.Parents, StringComparer.OrdinalIgnoreCase);
        parents[merge] = new[] { state.HeadAddress, remoteTip };
        world.Parents = parents;
        MoveHead(world.Refs, state.HeadBranch, merge);
        return $"合并 {remoteTip[..Math.Min(8, remoteTip.Length)]}，生成 {merge}";
    }

    private static string ApplyPushForce(WorldlineData world, RepoState state, string? remote)
    {
        if (string.IsNullOrWhiteSpace(remote) ||
            string.IsNullOrWhiteSpace(state.HeadBranch) ||
            string.IsNullOrWhiteSpace(state.HeadAddress))
        {
            return "没有可更新的远端分支";
        }

        var headName = state.HeadBranch
            .Replace("refs/heads/", string.Empty)
            .Replace("refs/remotes/", string.Empty);
        var key = remote + "/" + headName;
        if (!world.Refs.ContainsKey(key))
        {
            world.Refs[key] = state.HeadAddress;
            return $"新建远端引用 {key}";
        }

        var old = world.Refs[key];
        world.Refs[key] = state.HeadAddress;
        return old == state.HeadAddress
            ? $"远端引用 {key} 已指向 HEAD"
            : $"远端引用 {key} 从 {old[..Math.Min(8, old.Length)]} 更新到 HEAD";
    }

    private static string? TokenHash(string token)
    {
        var separator = token.IndexOf("@", StringComparison.Ordinal);
        return separator < 0 ? null : token[(separator + 1)..];
    }

    private static string? TokenPath(string token)
    {
        var separator = token.IndexOf("@", StringComparison.Ordinal);
        return separator < 0 ? null : token[..separator];
    }

    private static bool MatchesPath(string token, string? path) =>
        string.IsNullOrEmpty(path) ||
        string.Equals(TokenPath(token), path, StringComparison.Ordinal);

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

    /// <summary>
    /// 为一条命令构造 after 世界的轻量副本。
    ///
    /// 这里采用 copy-on-write 约定：
    /// - 所有数组字段（ContentStore / Worktree / Index / Stash / Contents）
    ///   只共享引用，不复制；
    /// - Parents 字典也共享引用；
    /// - 只有 Refs 字典复制，因为 Apply* 允许对 Refs 做原地增删。
    ///
    /// 这个约定依赖 Apply* 只"替换"整个数组/字典字段，不做原地写入。
    /// 如果后续新增的 Apply 方法原地修改共享数组，就会污染 before 世界，
    /// 也会破坏 D32 的 after 增量复用；新增命令时必须保持"替换而非修改"。
    /// </summary>
    private static WorldlineData Clone(WorldlineData source) =>
        new()
        {
            // 数组只读共享；Apply* 通过字段赋值生成新数组。
            ContentStore = source.ContentStore,
            // Refs 是唯一允许原地修改的字段，必须深复制。
            Refs = new Dictionary<string, string>(source.Refs, StringComparer.Ordinal),
            // Parents 只会在 commit/amend/merge 中整体替换成新字典，因此可以共享。
            Parents = source.Parents,
            Worktree = source.Worktree,
            Index = source.Index,
            Stash = source.Stash,
            Contents = source.Contents,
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
            if (branch.Name.EndsWith("/HEAD", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            refs[branch.Name] = branch.Address;
        }

        foreach (var tag in snapshot.Tags)
        {
            refs["refs/tags/" + tag.Name] = tag.Address;
        }

        var contentStore = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var parents = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        var treeRoots = new List<string>();

        var commitsTruncated = false;
        var commitsVisited = 0;
        // 多读一条用于判断是否超过闭包上限；不要把 +1 散落在调用方。
        var commits = await CommitCache.ReadAsync(
            repositoryPath, session, snapshot, SharedLimits.ReadCommitsLimit, ct);
        foreach (var record in commits)
        {
            if (commitsVisited >= SharedLimits.CheckupWindowCommits)
            {
                commitsTruncated = true;
                break;
            }

            commitsVisited++;
            contentStore.Add(record.Sha);
            parents[record.Sha] = record.Parents.ToArray();
            treeRoots.Add(record.TreeRoot);
        }

        var stashes = await session.ReadStashesAsync(ct);
        var remoteRefs = snapshot.RemoteBranches
            .Where(branch => !branch.Name.EndsWith("/HEAD", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(branch => branch.Name, branch => branch.Address, StringComparer.Ordinal);
        var working = await session.ReadWorkingTreeAsync(ct);

        static string ContentToken(string path, string? hash) =>
            path + "@" + (string.IsNullOrEmpty(hash) ? "deleted" : hash);

        var worktreeTokens = working.UnstagedFiles
            .Concat(working.UntrackedFiles)
            .Select(file => ContentToken(file.Path, file.WorkingTreeHash?.ToString()))
            .ToHashSet(StringComparer.Ordinal);
        var indexTokens = working.StagedFiles
            .Select(file => ContentToken(file.Path, file.IndexHash?.ToString()))
            .ToHashSet(StringComparer.Ordinal);
        var untrackedPaths = working.UntrackedFiles
            .Select(file => file.Path)
            .ToHashSet(StringComparer.Ordinal);
        var indexPaths = working.StagedFiles
            .Select(file => file.Path)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();

        var stashTokens = new HashSet<string>(StringComparer.Ordinal);
        if (stashes.Count > 0)
        {
            var newestStash = stashes[0];
            refs["refs/stash"] = newestStash.Address;
            contentStore.Add(newestStash.Address);
            var stashCommit = await session.ReadCommitAsync(newestStash.Address, ct);
            parents[newestStash.Address] = stashCommit?.Parents.ToArray() ?? Array.Empty<string>();
            if (stashCommit is not null)
            {
                var parent = stashCommit.Parents.FirstOrDefault();
                var delta = await session.ReadTreeDeltaAsync(parent, newestStash.Address, ct);
                foreach (var entry in delta)
                {
                    if (entry.NewAddress is { } address)
                    {
                        stashTokens.Add(ContentToken(entry.Path, address));
                        contentStore.Add(address);
                    }
                }
            }
        }

        var closureKey = ContentClosureKey.Build(snapshot, stashes, SharedLimits.CheckupWindowCommits);
        var contentsArray = await TreeClosureCache.ReadAsync(
            session, treeRoots, closureKey, ct);

        var contents = contentsArray.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var contentAddress in contents)
        {
            contentStore.Add(contentAddress);
        }

        var contentsComplete = !commitsTruncated;


        foreach (var file in working.StagedFiles)
        {
            if (file.IndexHash is { } stagedHash)
            {
                contentStore.Add(stagedHash.ToString());
            }
        }

        var headPaths = await session.ReadHeadTreePathsAsync(ct);
        var worktreePaths = working.UnstagedFiles
            .Concat(working.UntrackedFiles)
            .Concat(working.StagedFiles)
            .Select(file => file.Path)
            .Concat(headPaths)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();

        var world = new WorldlineData
        {
            ContentStore = contentStore.OrderBy(x => x, StringComparer.Ordinal).ToArray(),
            Refs = refs,
            Parents = parents,
            Worktree = worktreeTokens.ToArray(),
            Index = indexTokens.ToArray(),
            Stash = stashTokens.ToArray(),
            Contents = contents.ToArray(),
        };

        var preparedWorld = WorldlineApi.Prepare(world);
        return new RepoState(
            world,
            preparedWorld,
            snapshot.HeadBranch,
            snapshot.HeadAddress,
            parents,
            untrackedPaths,
            indexPaths,
            stashes.Count,
            snapshot.LocalBranches.Select(branch => branch.Name).ToArray(),
            worktreePaths,
            contentsComplete,
            remoteRefs,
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
        WorldlineSnapshot PreparedWorld,
        string? HeadBranch,
        string? HeadAddress,
        IReadOnlyDictionary<string, string[]> Parents,
        IReadOnlySet<string> UntrackedPaths,
        IReadOnlyList<string> IndexPaths,
        int StashCount,
        IReadOnlyList<string> LocalBranches,
        IReadOnlyList<string> WorktreePaths,
        bool ContentsComplete,
        IReadOnlyDictionary<string, string> RemoteRefs,
        IReadOnlyList<string> Remotes,
        IReadOnlyList<string> Tags,
        IReadOnlyList<string> RemoteBranches);
}
