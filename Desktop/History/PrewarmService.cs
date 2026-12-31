using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GitOrbita.Repository.Session;

namespace GitOrbita.Desktop.History;

/// <summary>
/// Background and on-demand cache warming. All tasks are best-effort:
/// failures never affect the visible load, and the current repository's token
/// cancels old work when the user switches repositories.
/// </summary>
public static class PrewarmService
{
    /// <summary>星图/内容预热覆盖的提交数；与模型闭包上限一致。</summary>
    public const int GraphCommitLimit = SharedLimits.MaxClosureCommits;

    /// <summary>命令面板预热需要多读一条，用来判断是否超过上限。</summary>
    public const int CommandCommitLimit = SharedLimits.ReadCommitsLimit;

    private static readonly object Gate = new();
    private static readonly Dictionary<string, Task> Running = new(StringComparer.Ordinal);
    private static CancellationTokenSource? currentCts;
    private static string? currentPath;

    public static void BeginRepository(string repositoryPath)
    {
        CancellationToken token;
        lock (Gate)
        {
            currentCts?.Cancel();
            currentCts?.Dispose();
            currentCts = new CancellationTokenSource();
            currentPath = repositoryPath;
            token = currentCts.Token;
        }

        Start(
            "background:" + repositoryPath,
            token,
            async ct =>
            {
                await Task.Delay(2500, ct).ConfigureAwait(false);
                await WarmCommitsAsync(repositoryPath, CommandCommitLimit, ct).ConfigureAwait(false);
                await WarmContentsAsync(repositoryPath, ct).ConfigureAwait(false);
            });
    }

    public static void WarmForCommand(string repositoryPath) =>
        StartForCurrent(
            repositoryPath,
            "command:" + repositoryPath,
            async (path, ct) =>
            {
                await WarmCommitsAsync(path, CommandCommitLimit, ct).ConfigureAwait(false);
                await WarmContentsAsync(path, ct).ConfigureAwait(false);
            });

    public static void WarmForStarMap(string repositoryPath) =>
        StartForCurrent(
            repositoryPath,
            "star:" + repositoryPath,
            (path, ct) => WarmCommitsAsync(path, GraphCommitLimit, ct));

    public static void Cancel()
    {
        lock (Gate)
        {
            currentCts?.Cancel();
            currentCts?.Dispose();
            currentCts = null;
            currentPath = null;
        }
    }

    private static void StartForCurrent(
        string repositoryPath,
        string key,
        Func<string, CancellationToken, Task> action)
    {
        CancellationToken token;
        string? path;
        lock (Gate)
        {
            path = currentPath;
            if (path is null ||
                currentCts is null ||
                !string.Equals(path, repositoryPath, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            token = currentCts.Token;
        }

        Start(key, token, ct => action(path, ct));
    }

    private static void Start(
        string key,
        CancellationToken token,
        Func<CancellationToken, Task> action)
    {
        var completion = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        lock (Gate)
        {
            if (Running.ContainsKey(key))
            {
                return;
            }

            // Register the placeholder before the worker can finish and
            // remove it; otherwise a fast completed task can leave a stale
            // entry that blocks all future prewarming for this key.
            Running[key] = completion.Task;
        }

        _ = Task.Run(
            async () =>
            {
                try
                {
                    await action(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"prewarm {key} failed: {ex.Message}");
                }
                finally
                {
                    lock (Gate)
                    {
                        Running.Remove(key);
                    }

                    completion.TrySetResult();
                }
            },
            CancellationToken.None);
    }

    private static async Task WarmCommitsAsync(
        string repositoryPath,
        int maxCount,
        CancellationToken ct)
    {
        var opened = await RepositorySessions.OpenAsync(repositoryPath, ct).ConfigureAwait(false);
        if (!opened.Succeeded)
        {
            return;
        }

        await using var session = opened.Session!;
        var snapshot = await session.ReadSnapshotAsync(ct).ConfigureAwait(false);
        await CommitCache.ReadAsync(
            repositoryPath, session, snapshot, maxCount, ct).ConfigureAwait(false);
    }

    private static async Task WarmContentsAsync(string repositoryPath, CancellationToken ct)
    {
        var opened = await RepositorySessions.OpenAsync(repositoryPath, ct).ConfigureAwait(false);
        if (!opened.Succeeded)
        {
            return;
        }

        await using var session = opened.Session!;
        var snapshot = await session.ReadSnapshotAsync(ct).ConfigureAwait(false);
        var commits = await CommitCache.ReadAsync(
            repositoryPath,
            session,
            snapshot,
            CommandCommitLimit,
            ct).ConfigureAwait(false);
        var treeRoots = commits
            .Take(GraphCommitLimit)
            .Select(record => record.TreeRoot)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (treeRoots.Length == 0)
        {
            return;
        }

        var stashes = await session.ReadStashesAsync(ct).ConfigureAwait(false);
        var key = ContentClosureKey.Build(snapshot, stashes, GraphCommitLimit);
        await TreeClosureCache.ReadAsync(session, treeRoots, key, ct).ConfigureAwait(false);
    }
}
