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
    DeleteBranch,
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
    CommandRequest Request,
    string CommandText,
    string Description,
    string Verdict,
    string Detail);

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

        void Add(CommandRequest request, string commandText, string description)
        {
            var result = ClassifyState(state, request);
            suggestions.Add(new CommandSuggestion(
                request, commandText, description, result.Verdict, result.Detail));
        }

        Add(new CommandRequest(CommandKind.Commit), "git commit -m \"...\"", "提交当前暂存内容");

        Add(new CommandRequest(CommandKind.CleanUntracked), "git clean -fd", "删除未跟踪文件");

        var parent = state.HeadAddress is not null &&
                     state.Parents.TryGetValue(state.HeadAddress, out var parents)
            ? parents.FirstOrDefault()
            : null;
        if (!string.IsNullOrWhiteSpace(parent))
        {
            Add(new CommandRequest(CommandKind.ResetSoft), "git reset --soft HEAD~1", "回退最近一次提交，保留工作区");
        }

        if (state.World.Worktree.Length > 0)
        {
            Add(new CommandRequest(CommandKind.ResetHard), "git reset --hard HEAD", "丢弃工作区修改与未跟踪内容");
        }

        var branch = state.LocalBranches.FirstOrDefault(
            name => !string.Equals(name, state.HeadBranch, StringComparison.Ordinal));
        if (!string.IsNullOrWhiteSpace(branch))
        {
            Add(new CommandRequest(CommandKind.DeleteBranch, branch), $"git branch -D {branch}", "删除本地分支");
        }

        return suggestions;
    }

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

            case CommandKind.DeleteBranch:
                detail = ApplyDeleteBranch(after, request.BranchName);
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
        if (!string.IsNullOrWhiteSpace(headBranch) && refs.ContainsKey(headBranch))
        {
            refs[headBranch] = target;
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
            snapshot.LocalBranches.Select(branch => branch.Name).ToArray());
    }

    private sealed record RepoState(
        WorldlineData World,
        string? HeadBranch,
        string? HeadAddress,
        IReadOnlyDictionary<string, string[]> Parents,
        IReadOnlySet<string> UntrackedHashes,
        IReadOnlyList<string> LocalBranches);
}
