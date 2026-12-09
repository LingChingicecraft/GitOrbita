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
    UnstagePath,
    SwitchBranch,
    DeleteBranch,
    DeleteTag,
    AmendCommit,
    RestorePath,
    Inspect,
    ResetSoft,
    ResetMixed,
    ResetHard,
    PushForce,
    CleanUntracked,
    Checkout,
}

public sealed record CommandRequest(
    CommandKind Kind,
    string? BranchName = null,
    string? RemoteName = null,
    string? Path = null);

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
            var takesRemote = definition.Parameters.Any(parameter => parameter.Kind == CommandParameterKind.Remote);
            var takesPath = definition.SupportsPathParameter;
            var branch = takesRefName && options is { Count: > 0 } ? options[0] : null;
            var remote = takesRemote && options is { Count: > 0 } ? options[0] : null;
            var path = takesPath && options is { Count: > 0 } ? options[0] : null;
            var request = new CommandRequest(definition.Kind!.Value, branch, remote, path);

            CommandClassification result;
            if ((takesRefName || takesRemote || takesPath) && options is { Count: > 0 })
            {
                result = options
                    .Select(option => ClassifyState(
                        state,
                        new CommandRequest(
                            definition.Kind!.Value,
                            takesRefName ? option : branch,
                            takesRemote ? option : remote,
                            takesPath ? option : path)))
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

        if (dropIndex)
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
        world.Index = world.Index
            .Where(token => !MatchesPath(token, path))
            .ToArray();
        return before == world.Index.Length
            ? $"路径 {path ?? "(全部)"} 不在索引中"
            : $"从索引移除 {before - world.Index.Length} 项内容，对象仍保留";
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

    private static string ApplyPushForce(WorldlineData world, RepoState state, string? remote)
    {
        if (string.IsNullOrWhiteSpace(remote) ||
            string.IsNullOrWhiteSpace(state.HeadBranch) ||
            string.IsNullOrWhiteSpace(state.HeadAddress))
        {
            return "没有可更新的远端分支";
        }

        var key = remote + "/" + state.HeadBranch;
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
            Index = source.Index.ToArray(),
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

        foreach (var file in working.StagedFiles)
        {
            if (file.IndexHash is { } stagedHash)
            {
                objects.Add(stagedHash.ToString());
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
            Objects = objects.OrderBy(x => x, StringComparer.Ordinal).ToArray(),
            Refs = refs,
            Parents = parents,
            Worktree = worktreeTokens.ToArray(),
            Index = indexTokens.ToArray(),
        };

        return new RepoState(
            world,
            snapshot.HeadBranch,
            snapshot.HeadAddress,
            parents,
            untrackedPaths,
            indexPaths,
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
        IReadOnlySet<string> UntrackedPaths,
        IReadOnlyList<string> IndexPaths,
        IReadOnlyList<string> LocalBranches,
        IReadOnlyList<string> WorktreePaths,
        IReadOnlyList<string> Remotes,
        IReadOnlyList<string> Tags,
        IReadOnlyList<string> RemoteBranches);
}
