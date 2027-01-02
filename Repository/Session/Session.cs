using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using GitOrbita.Repository;
using GitOrbita.Repository.Collections;
using GitOrbita.Repository.Internal;
using GitOrbita.Repository.Primitive;
using GitOrbita.Repository.Structures;

namespace GitOrbita.Repository.Session;

/// <summary>
/// D3 的会话入口骨架：把“打开仓库”变成可区分失败态的会话对象。
/// 本版本只读快照 / remote 列表 / 工作区状态 / 本地同步提示；
/// 流式提交、批量读取等按 D3 后续补齐。
/// </summary>
public interface IRepositorySession : IAsyncDisposable
{
    RepoIdentity Identity { get; }

    ValueTask<RepoSnapshot> ReadSnapshotAsync(CancellationToken ct = default);

    ValueTask<IReadOnlyList<RemoteRefInfo>> ReadRemotesAsync(CancellationToken ct = default);

    ValueTask<IReadOnlyList<StashInfo>> ReadStashesAsync(CancellationToken ct = default);

    /// <summary>遍历 tips 可达的提交树，返回所有 tree/blob 对象地址（不含 commit）。</summary>
    ValueTask<ContentClosureResult> ReadContentClosureAsync(
        IReadOnlyList<string> tips,
        int? maxCommits = null,
        CancellationToken ct = default);

    ValueTask<ContentClosureResult> ReadTreeClosureAsync(
        IReadOnlyList<string> treeRoots,
        CancellationToken ct = default);

    ValueTask<WorkingDirectoryStatus> ReadWorkingTreeAsync(CancellationToken ct = default);

    ValueTask<SyncState> ReadSyncAsync(string remoteName, CancellationToken ct = default);

    /// <summary>HEAD 树中的全部文件路径（供工作区诊断做大小写/路径比对）。</summary>
    ValueTask<IReadOnlyList<string>> ReadHeadTreePathsAsync(CancellationToken ct = default);

    /// <summary>读取单个提交；不存在时返回 null。</summary>
    ValueTask<CommitRecord?> ReadCommitAsync(string sha, CancellationToken ct = default);

    /// <summary>两棵树之间的文件级差异（fromSha 为 null 表示空树）。</summary>
    ValueTask<IReadOnlyList<TreeDeltaEntry>> ReadTreeDeltaAsync(
        string? fromSha, string toSha, CancellationToken ct = default);

    /// <summary>按内容地址读取 blob 原始字节。</summary>
    ValueTask<byte[]> ReadBlobAsync(string address, CancellationToken ct = default);

    /// <summary>流式读取提交（从 HEAD 与全部分支出发，按时间倒序，子先于父）。</summary>
    IAsyncEnumerable<CommitRecord> ReadCommitsAsync(
        CommitOrder order,
        int? maxCount = null,
        CancellationToken ct = default);

    /// <summary>
    /// 流式读取浏览直读路径所需的提交头字段（不保留完整 message/tree/committer 身份）。
    /// </summary>
    /// <remarks>
    /// 窗口选择和输出顺序与 <see cref="ReadCommitsAsync"/> 相同；区别是每项只包含
    /// CommitStore 热列需要的字段，且对象 ID 保持 20 字节 ContentAddress（R-1）。
    /// 缺失提交与边界父提交仍交给上层按 R-17 的 Boundary/Missing 状态判定。
    /// </remarks>
    IAsyncEnumerable<CommitHeader> ReadCommitHeadersAsync(
        CommitOrder order,
        int? maxCount = null,
        CancellationToken ct = default);
}

public sealed record RepoIdentity(string Path, string? HeadBranch, string? HeadAddress);

public sealed record RemoteRefInfo(string Name, string Url);

public sealed record StashInfo(string Address, string Message);

public sealed record ContentClosureResult(
    IReadOnlyList<string> ContentAddresses,
    bool Complete,
    int CommitsVisited,
    int CommitLimit);

public sealed record RefInfo(string Name, string Address);

public enum TreeChangeKind
{
    Added,
    Modified,
    Deleted,
}

public sealed record TreeDeltaEntry(
    string Path,
    TreeChangeKind Kind,
    string? OldAddress,
    string? NewAddress);

public enum CommitOrder
{
    TimeDescending,
    Discovery,
}

public sealed record CommitRecord(
    string Sha,
    IReadOnlyList<string> Parents,
    string TreeRoot,
    Signature Author,
    Signature Committer,
    string Subject,
    string Body);

public sealed record RepoSnapshot(
    string? HeadBranch,
    string? HeadAddress,
    IReadOnlyList<RefInfo> LocalBranches,
    IReadOnlyList<RefInfo> RemoteBranches,
    IReadOnlyList<RefInfo> Tags,
    IReadOnlyList<RemoteRefInfo> Remotes);

public sealed record SyncState(
    string Remote,
    string? LocalTip,
    string? RemoteTrackingTip,
    int? Ahead,
    int? Behind,
    string Note);

public enum RepoErrorKind
{
    NotARepository,
    UnsupportedFormat,
    UnsupportedIndexVersion,
    CorruptContent,
    PartialRead,
    Unknown,
}

public sealed record RepoError(RepoErrorKind Kind, string Message);

public sealed class SessionOpenResult
{
    private SessionOpenResult(IRepositorySession? session, RepoError? error)
    {
        this.Session = session;
        this.Error = error;
    }

    public IRepositorySession? Session { get; }

    public RepoError? Error { get; }

    public bool Succeeded => this.Session is not null;

    internal static SessionOpenResult Ok(IRepositorySession session) => new(session, null);

    internal static SessionOpenResult Fail(RepoError error) => new(null, error);
}

public static class RepositorySessions
{
    public static async Task<SessionOpenResult> OpenAsync(
        string repositoryPath, CancellationToken ct = default)
    {
        try
        {
            var repository = await Repository.Factory.OpenStructureAsync(repositoryPath, ct);
            return SessionOpenResult.Ok(new RepositorySession(repository));
        }
        catch (ArgumentException ex)
        {
            return SessionOpenResult.Fail(new RepoError(RepoErrorKind.NotARepository, ex.Message));
        }
        catch (InvalidDataException ex)
        {
            return SessionOpenResult.Fail(new RepoError(RepoErrorKind.CorruptContent, ex.Message));
        }
        catch (NotSupportedException ex)
        {
            return SessionOpenResult.Fail(new RepoError(RepoErrorKind.UnsupportedFormat, ex.Message));
        }
        catch (Exception ex)
        {
            return SessionOpenResult.Fail(
                new RepoError(RepoErrorKind.Unknown, $"{ex.GetType().Name}: {ex.Message}"));
        }
    }
}

internal sealed partial class RepositorySession : IRepositorySession
{
    private readonly StructuredRepository repository;

    public RepositorySession(StructuredRepository repository)
    {
        this.repository = repository;
    }

    public RepoIdentity Identity => new(
        this.repository.GitPath,
        this.repository.Head?.Name,
        this.repository.Head?.Head.ToString());

    public async ValueTask<RepoSnapshot> ReadSnapshotAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var local = this.repository.BranchesAll.Values
            .SelectMany(b => b)
            .Where(b => !b.IsRemote)
            .Select(b => new RefInfo(b.Name, b.Head.ToString()))
            .ToArray();

        var remote = this.repository.BranchesAll.Values
            .SelectMany(b => b)
            .Where(b => b.IsRemote)
            .Select(b => new RefInfo(b.Name, b.Head.ToString()))
            .ToArray();

        var tags = this.repository.Tags.Values
            .Select(t => new RefInfo(t.Name, t.TargetAddress.ToString()))
            .ToArray();

        var remotes = await this.ReadRemotesAsync(ct);

        return new RepoSnapshot(
            this.repository.Head?.Name,
            this.repository.Head?.Head.ToString(),
            local,
            remote,
            tags,
            remotes);
    }

    public ValueTask<IReadOnlyList<RemoteRefInfo>> ReadRemotesAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        IReadOnlyList<RemoteRefInfo> remotes = this.repository.RemoteUrls
            .Select(pair => new RemoteRefInfo(pair.Key, pair.Value))
            .ToArray();

        return ValueTask.FromResult(remotes);
    }
    public async ValueTask<ContentClosureResult> ReadContentClosureAsync(
        IReadOnlyList<string> tips,
        int? maxCommits = null,
        CancellationToken ct = default)
    {
        var visitedCommits = new HashSet<ContentAddress>();
        var pending = new Stack<ContentAddress>();
        var roots = new HashSet<ContentAddress>();

        foreach (var tip in tips)
        {
            if (ContentAddress.TryParse(tip, out var address))
            {
                pending.Push(address);
            }
        }

        var limit = maxCommits ?? 50000;
        var commits = 0;
        while (pending.Count > 0 && commits < limit)
        {
            ct.ThrowIfCancellationRequested();
            var commitAddress = pending.Pop();
            if (!visitedCommits.Add(commitAddress))
            {
                continue;
            }

            var commit = await this.repository.GetCommitAsync(commitAddress);
            if (commit is null)
            {
                continue;
            }

            commits++;
            roots.Add(commit.treeRoot);
            foreach (var parent in commit.Parents)
            {
                pending.Push(parent);
            }
        }

        // 树按 hash 去重后分层并行读取；不再对每个 commit 递归加载整棵树。
        var addresses = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        var visitedTrees = new ConcurrentDictionary<ContentAddress, byte>();
        var current = roots.ToArray();
        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = 16,
            CancellationToken = ct,
        };

        while (current.Length > 0)
        {
            var next = new ConcurrentBag<ContentAddress>();
            await Parallel.ForEachAsync(current, options, async (treeAddress, token) =>
            {
                if (!visitedTrees.TryAdd(treeAddress, 0))
                {
                    return;
                }

                addresses.TryAdd(treeAddress.ToString(), 0);
                var tree = await RepositoryAccessor.ReadTreeAsync(this.repository, treeAddress, token);
                foreach (var entry in tree.Children)
                {
                    switch (entry.SpecialModes)
                    {
                        case PrimitiveSpecialModes.Directory:
                            next.Add(entry.ContentAddress);
                            break;
                        case PrimitiveSpecialModes.Blob:
                            addresses.TryAdd(entry.ContentAddress.ToString(), 0);
                            break;
                    }
                }
            });

            current = next
                .Distinct()
                .ToArray();
        }

        return new ContentClosureResult(
            addresses.Keys.ToArray(),
            pending.Count == 0,
            commits,
            limit);
    }
    public async ValueTask<ContentClosureResult> ReadTreeClosureAsync(
        IReadOnlyList<string> treeRoots,
        CancellationToken ct = default)
    {
        var addresses = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        var visitedTrees = new ConcurrentDictionary<ContentAddress, byte>();
        var rootList = new List<ContentAddress>();
        foreach (var root in treeRoots)
        {
            if (ContentAddress.TryParse(root, out var address))
            {
                rootList.Add(address);
            }
        }

        var roots = rootList.ToArray();
        var current = roots;
        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = 16,
            CancellationToken = ct,
        };

        while (current.Length > 0)
        {
            var next = new ConcurrentBag<ContentAddress>();
            await Parallel.ForEachAsync(current, options, async (treeAddress, token) =>
            {
                if (!visitedTrees.TryAdd(treeAddress, 0))
                {
                    return;
                }

                addresses.TryAdd(treeAddress.ToString(), 0);
                var tree = await RepositoryAccessor.ReadTreeAsync(this.repository, treeAddress, token);
                foreach (var entry in tree.Children)
                {
                    switch (entry.SpecialModes)
                    {
                        case PrimitiveSpecialModes.Directory:
                            next.Add(entry.ContentAddress);
                            break;
                        case PrimitiveSpecialModes.Blob:
                            addresses.TryAdd(entry.ContentAddress.ToString(), 0);
                            break;
                    }
                }
            });

            current = next.Distinct().ToArray();
        }

        return new ContentClosureResult(addresses.Keys.ToArray(), true, roots.Length, roots.Length);
    }
    public async ValueTask<IReadOnlyList<StashInfo>> ReadStashesAsync(CancellationToken ct = default)
    {
        var entries = await RepositoryAccessor.ReadStashesAsync(this.repository, ct);
        return entries
            .Select(entry => new StashInfo(entry.Current.ToString(), entry.Message))
            .ToArray();
    }

    public async ValueTask<WorkingDirectoryStatus> ReadWorkingTreeAsync(CancellationToken ct = default) =>
        await this.repository.GetWorkingDirectoryStatusAsync(ct);

    public ValueTask<SyncState> ReadSyncAsync(string remoteName, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var head = this.repository.Head;
        if (head is null)
        {
            return ValueTask.FromResult(new SyncState(
                remoteName, null, null, null, null, "仓库没有 HEAD"));
        }

        var trackingName = remoteName + "/" + head.Name;
        var tracking = this.repository.BranchesAll.Values
            .SelectMany(b => b)
            .FirstOrDefault(b => b.IsRemote && string.Equals(b.Name, trackingName, StringComparison.Ordinal));

        if (tracking is null)
        {
            return ValueTask.FromResult(new SyncState(
                remoteName,
                head.Head.ToString(),
                null,
                null,
                null,
                $"本地没有跟踪分支 {trackingName}"));
        }

        return ValueTask.FromResult(new SyncState(
            remoteName,
            head.Head.ToString(),
            tracking.Head.ToString(),
            null,
            null,
            "仅返回本地跟踪指向；ahead/behind 距离待后续实现"));
    }

    public async ValueTask<IReadOnlyList<TreeDeltaEntry>> ReadTreeDeltaAsync(
        string? fromSha, string toSha, CancellationToken ct = default)
    {
        var toMap = await this.ReadTreeMapAsync(toSha, ct);
        var fromMap = string.IsNullOrEmpty(fromSha)
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : await this.ReadTreeMapAsync(fromSha, ct);

        var entries = new List<TreeDeltaEntry>();
        foreach (var path in fromMap.Keys.Union(toMap.Keys).OrderBy(p => p, StringComparer.Ordinal))
        {
            fromMap.TryGetValue(path, out var oldAddress);
            toMap.TryGetValue(path, out var newAddress);

            if (oldAddress is not null && newAddress is not null &&
                string.Equals(oldAddress, newAddress, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var kind = oldAddress is null
                ? TreeChangeKind.Added
                : newAddress is null
                    ? TreeChangeKind.Deleted
                    : TreeChangeKind.Modified;

            entries.Add(new TreeDeltaEntry(path, kind, oldAddress, newAddress));
            if (entries.Count >= 5000)
            {
                break;
            }
        }

        return entries;
    }

    public async ValueTask<byte[]> ReadBlobAsync(string address, CancellationToken ct = default)
    {
        await using var stream = await RepositoryAccessor.OpenBlobAsync(
            this.repository, ContentAddress.Parse(address), ct);
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, ct);
        return buffer.ToArray();
    }

    private async ValueTask<Dictionary<string, string>> ReadTreeMapAsync(
        string sha, CancellationToken ct)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        var commit = await this.repository.GetCommitAsync(ContentAddress.Parse(sha));
        if (commit is null)
        {
            return map;
        }

        var root = await commit.GetTreeRootAsync(ct);
        var stack = new Stack<(TreeEntry[] Entries, string Prefix)>();
        stack.Push((root.Children, string.Empty));

        while (stack.Count > 0 && map.Count < 5000)
        {
            ct.ThrowIfCancellationRequested();
            var (entries, prefix) = stack.Pop();
            foreach (var entry in entries)
            {
                switch (entry)
                {
                    case TreeBlobEntry blob:
                        map[prefix + blob.Name] = blob.ContentAddress.ToString();
                        break;
                    case TreeDirectoryEntry dir:
                        stack.Push((dir.Children, prefix + dir.Name + "/"));
                        break;
                }

                if (map.Count >= 5000)
                {
                    break;
                }
            }
        }

        return map;
    }

    public async ValueTask<CommitRecord?> ReadCommitAsync(string sha, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var commit = await this.repository.GetCommitAsync(ContentAddress.Parse(sha));
        return commit is null ? null : ToRecord(commit, sha);
    }

    public async IAsyncEnumerable<CommitRecord> ReadCommitsAsync(
        CommitOrder order,
        int? maxCount = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var limit = maxCount ?? 2000;
        var visited = new HashSet<ContentAddress>();
        var commits = new Dictionary<ContentAddress, Commit>();
        var queue = new PriorityQueue<ContentAddress, long>();

        void Enqueue(ContentAddress address, DateTimeOffset time)
        {
            if (visited.Add(address))
            {
                queue.Enqueue(address, -time.UtcTicks);
            }
        }

        if (this.repository.Head is { } head)
        {
            Enqueue(head.Head, DateTimeOffset.MinValue);
        }

        foreach (var branch in this.repository.BranchesAll.Values.SelectMany(b => b))
        {
            Enqueue(branch.Head, DateTimeOffset.MinValue);
        }

        var emitted = 0;
        while (queue.Count > 0 && emitted < limit)
        {
            ct.ThrowIfCancellationRequested();
            var sha = queue.Dequeue();
            if (!commits.TryGetValue(sha, out var commit))
            {
                commit = await this.repository.GetCommitAsync(sha);
                if (commit is null)
                {
                    continue;
                }

                commits[sha] = commit;
            }

            yield return ToRecord(commit, sha.ToString());
            emitted++;

            foreach (var parent in commit.Parents)
            {
                if (commits.TryGetValue(parent, out var parentCommit))
                {
                    Enqueue(parent, parentCommit.Committer.Date);
                    continue;
                }

                var loaded = await this.repository.GetCommitAsync(parent);
                if (loaded is null)
                {
                    continue;
                }

                commits[parent] = loaded;
                Enqueue(parent, order == CommitOrder.TimeDescending
                    ? loaded.Committer.Date
                    : DateTimeOffset.MinValue);
            }
        }
    }

    private static CommitRecord ToRecord(Commit commit, string sha) => new(
        sha,
        commit.Parents.Select(p => p.ToString()).ToArray(),
        commit.treeRoot.ToString(),
        commit.Author,
        commit.Committer,
        commit.Subject,
        commit.Body);

    public async ValueTask<IReadOnlyList<string>> ReadHeadTreePathsAsync(CancellationToken ct = default)
    {
        var paths = new List<string>();
        if (this.repository.Head is not { } head)
        {
            return paths;
        }

        var commit = await this.repository.GetCommitAsync(head.Head);
        if (commit is null)
        {
            return paths;
        }

        var root = await commit.GetTreeRootAsync(ct);
        var stack = new Stack<(TreeEntry[] Entries, string Prefix)>();
        stack.Push((root.Children, string.Empty));

        while (stack.Count > 0 && paths.Count < 5000)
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

                if (paths.Count >= 5000)
                {
                    break;
                }
            }
        }

        return paths;
    }

    public ValueTask DisposeAsync()
    {
        this.repository.Dispose();
        return ValueTask.CompletedTask;
    }
}
