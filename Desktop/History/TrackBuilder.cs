using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GitOrbita.Repository;
using GitOrbita.Repository.Session;

namespace GitOrbita.Desktop.History;

// TrackBuilder still produces view-model objects (TrackInfo, TrackStation,
// TrackTurnout, TrackDiagram), but the commit data behind them now comes from
// CommitStore instead of a private CommitCache list. Two details matter:
//
// - A store may be passed in by MainWindow when the track tab is showing the
//   same repository as the flow tab. That reuses the already-built browse
//   window and avoids loading the same commits twice. The store is immutable
//   after CommitStoreLoader returns, so sharing it across the two tabs is safe.
// - A branch tip can be outside the browse window. In that case the helper
//   reads the single commit from the repository session instead of inventing a
//   row in the store. The station is still added so branch navigation continues
//   to work; its commit data just comes from the fallback path.
//
// The track builder's own reachability caches remain string-keyed because
// TrackStation and TrackTurnout already use SHAs for UI identity. The CommitStore
// boundary is still SoA: the helper projects one stored row into the small
// TrackCommit view object only when that branch/commit actually needs a station.
// A future track projection can replace these view objects with a row source,
// but the commit columns will not need to change.
public sealed class TrackStation
{
    public required string Sha { get; init; }

    public required string ShortSha { get; init; }

    public required string Subject { get; init; }

    public required string Author { get; init; }

    public required DateTimeOffset Time { get; init; }

    public required int Track { get; init; }

    public required string[] Parents { get; init; }

    public double Y { get; set; }
}

public sealed class TrackTurnout
{
    public required int FromTrack { get; init; }

    public required int ToTrack { get; init; }

    public required string OlderSha { get; init; }

    public required string NewerSha { get; init; }

    /// <summary>True when this is a real fork/merge; false when it is only a "line ended" hint.</summary>
    public required bool Solid { get; init; }
}

public sealed class TrackInfo
{
    public required string Name { get; init; }

    public required int Index { get; init; }

    public required bool IsRemote { get; init; }

    public required bool IsMerged { get; init; }

    public DateTimeOffset? TipTime { get; init; }
}

public sealed class TrackDiagram
{
    public required IReadOnlyList<TrackInfo> Tracks { get; init; }

    public required IReadOnlyList<TrackStation> Stations { get; init; }

    public required IReadOnlyList<TrackTurnout> Turnouts { get; init; }

    public required double Width { get; init; }

    public required double Height { get; init; }
}

/// <summary>
/// Metro-style track diagram: one vertical column per branch, stations at commits,
/// turnouts where branches fork or merge. Data comes from the D3 session.
/// </summary>
public static class TrackBuilder
{
    // 轨道图属于“浏览窗口”：提交枚举、站点数、每轨站点数都共用这一层上限，
    // 不借用体检窗口或星图渲染上限。
    private const int MaxStations = SharedLimits.BrowseWindowCommits;
    private const int MaxPerTrack = SharedLimits.BrowseWindowCommits;
    public const double TrackWidth = 240;
    private const double StationSpacing = 58;
    private const double TopMargin = 80;

    public static Task<TrackDiagram> BuildAsync(string repositoryPath, CancellationToken ct) =>
        BuildAsync(repositoryPath, null, ct);

    /// <summary>
    /// Builds the track diagram against a CommitStore. MainWindow passes the
    /// already-loaded browse store when it belongs to the same repository;
    /// otherwise this method loads one through the same contract.
    /// </summary>
    public static async Task<TrackDiagram> BuildAsync(
        string repositoryPath,
        CommitStore? store,
        CancellationToken ct)
    {
        var opened = await RepositorySessions.OpenAsync(repositoryPath, ct);
        if (!opened.Succeeded)
        {
            throw new InvalidOperationException(
                $"无法打开仓库：{opened.Error?.Kind}: {opened.Error?.Message}");
        }

        await using var session = opened.Session!;
        var snapshot = await session.ReadSnapshotAsync(ct);
        // D37: the track view shares the same direct browse loader as the flow
        // graph. It receives a CommitStore built from CommitHeader, never a
        // CommitCache list; the existing Kahn row order is preserved.
        var commitStore = store ?? await CommitStoreLoader.LoadAsync(
            session, snapshot, SharedLimits.BrowseWindowCommits, ct);
        var commitBySha = new Dictionary<string, TrackCommit?>(StringComparer.OrdinalIgnoreCase);
        var headName = snapshot.HeadBranch;

        var branches = snapshot.LocalBranches
            .OrderBy(b => string.Equals(b.Name, headName, StringComparison.Ordinal) ? 0 : 1)
            .ThenBy(b => b.Name, StringComparer.Ordinal)
            .Select(b => new BranchView(b.Name, b.Address, false))
            .Concat(snapshot.RemoteBranches
                .Where(b => !b.Name.EndsWith("/HEAD", StringComparison.Ordinal))
                .OrderBy(b => b.Name, StringComparer.Ordinal)
                .Select(b => new BranchView(b.Name, b.Address, true)))
            .ToList();

        // Reachable from HEAD: used for the "hide merged" filter.
        // The store is the preferred source; a branch tip outside the browse
        // window falls back to the repository session instead of faking a row.
        async Task<TrackCommit?> ReadCommitAsync(string sha)
        {
            if (commitBySha.TryGetValue(sha, out var cached))
            {
                return cached;
            }

            TrackCommit? commit = null;
            if (ContentAddress.TryParse(sha, out var oid) &&
                commitStore.TryGetRow(oid, out var row))
            {
                commit = FromStore(commitStore, row);
            }
            else
            {
                var loaded = await session.ReadCommitAsync(sha, ct);
                if (loaded is not null)
                {
                    commit = FromRecord(loaded);
                }
            }

            commitBySha[sha] = commit;
            return commit;
        }

        var headReachable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(snapshot.HeadAddress))
        {
            var queue = new Queue<string>();
            queue.Enqueue(snapshot.HeadAddress);
            while (queue.Count > 0 && headReachable.Count < SharedLimits.BrowseWindowCommits)
            {
                ct.ThrowIfCancellationRequested();
                var sha = queue.Dequeue();
                if (!headReachable.Add(sha))
                {
                    continue;
                }

                var commit = await ReadCommitAsync(sha);
                if (commit is null)
                {
                    continue;
                }

                foreach (var parent in commit.Parents)
                {
                    queue.Enqueue(parent);
                }
            }
        }

        var tracks = new List<TrackInfo>(branches.Count);
        var owner = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var stations = new List<TrackStation>();
        var pending = new List<(string OlderSha, int FromTrack, int ToTrack, string NewerSha)>();

        for (var track = 0; track < branches.Count && stations.Count < MaxStations; track++)
        {
            var branch = branches[track];
            var tipCommit = await ReadCommitAsync(branch.Address);

            tracks.Add(new TrackInfo
            {
                Name = branch.Name,
                Index = track,
                IsRemote = branch.IsRemote,
                IsMerged = !string.IsNullOrEmpty(snapshot.HeadAddress) &&
                           !string.Equals(branch.Address, snapshot.HeadAddress, StringComparison.OrdinalIgnoreCase) &&
                           headReachable.Contains(branch.Address),
                TipTime = tipCommit?.Time,
            });

            // A branch whose tip is already part of an earlier track still gets its own station.
            if (owner.TryGetValue(branch.Address, out var sharedTrack))
            {
                if (tipCommit is not null)
                {
                    stations.Add(new TrackStation
                    {
                        Sha = branch.Address,
                        ShortSha = branch.Address[..7],
                        Subject = tipCommit.Subject,
                        Author = tipCommit.Author,
                        Time = tipCommit.Time,
                        Track = track,
                        Parents = tipCommit.Parents.ToArray(),
                    });
                    pending.Add((branch.Address, sharedTrack, track, branch.Address));
                }

                continue;
            }

            var sha = branch.Address;
            var steps = 0;
            var lastSha = string.Empty;

            while (steps < MaxPerTrack && stations.Count < MaxStations)
            {
                ct.ThrowIfCancellationRequested();

                if (owner.TryGetValue(sha, out var otherTrack))
                {
                    pending.Add((sha, otherTrack, track, lastSha));
                    break;
                }

                var commit = await ReadCommitAsync(sha);
                if (commit is null)
                {
                    break;
                }

                owner[sha] = track;
                stations.Add(new TrackStation
                {
                    Sha = sha,
                    ShortSha = sha[..7],
                    Subject = commit.Subject,
                    Author = commit.Author,
                    Time = commit.Time,
                    Track = track,
                    Parents = commit.Parents.ToArray(),
                });

                lastSha = sha;
                steps++;

                if (commit.Parents.Length == 0)
                {
                    break;
                }

                sha = commit.Parents[0];
            }
        }

        // Time runs top (newest) to bottom (oldest), matching the swimlane reading order.
        var yBySha = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var ordered = stations
            .GroupBy(s => s.Sha, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderByDescending(s => s.Time)
            .ThenBy(s => s.Sha, StringComparer.Ordinal)
            .ToList();
        for (var i = 0; i < ordered.Count; i++)
        {
            yBySha[ordered[i].Sha] = TopMargin + (i * StationSpacing);
        }

        foreach (var station in stations)
        {
            station.Y = yBySha[station.Sha];
        }

        var turnouts = new List<TrackTurnout>();
        var seen = new HashSet<(int, int, string)>();
        var bySha = stations
            .GroupBy(s => s.Sha, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        void AddTurnout(string older, string newer, int fromTrack, int toTrack, bool solid)
        {
            if (!bySha.ContainsKey(older) || !bySha.ContainsKey(newer))
            {
                return;
            }

            if (!seen.Add((fromTrack, toTrack, older + newer)))
            {
                return;
            }

            turnouts.Add(new TrackTurnout
            {
                FromTrack = fromTrack,
                ToTrack = toTrack,
                OlderSha = older,
                NewerSha = newer,
                Solid = solid,
            });
        }

        var reachCache = new Dictionary<int, HashSet<string>>();

        async Task<HashSet<string>> ReachableFromTrackAsync(int track)
        {
            if (reachCache.TryGetValue(track, out var cached))
            {
                return cached;
            }

            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var queue = new Queue<string>();
            queue.Enqueue(branches[track].Address);
            while (queue.Count > 0 && set.Count < 5000)
            {
                var sha = queue.Dequeue();
                if (!set.Add(sha))
                {
                    continue;
                }

                var commit = await ReadCommitAsync(sha);
                if (commit is null)
                {
                    continue;
                }

                foreach (var parent in commit.Parents)
                {
                    queue.Enqueue(parent);
                }
            }

            reachCache[track] = set;
            return set;
        }

        foreach (var (olderSha, fromTrack, toTrack, newerSha) in pending)
        {
            var hasOwnStations = stations.Any(s => s.Track == toTrack && s.Sha != olderSha);
            var reachable = await ReachableFromTrackAsync(fromTrack);
            var merged = reachable.Contains(branches[toTrack].Address);
            AddTurnout(olderSha, newerSha, fromTrack, toTrack, hasOwnStations && !merged);
        }

        foreach (var station in stations)
        {
            foreach (var parent in station.Parents.Skip(1))
            {
                if (bySha.TryGetValue(parent, out var parentStation))
                {
                    AddTurnout(parent, station.Sha, parentStation.Track, station.Track, true);
                }
            }
        }

        return new TrackDiagram
        {
            Tracks = tracks,
            Stations = stations,
            Turnouts = turnouts,
            Width = 40 + (tracks.Count * TrackWidth) + 40,
            Height = TopMargin + (ordered.Count * StationSpacing) + 80,
        };
    }

    /// <summary>
    /// Project one stored row into the small view object used by the track
    /// builder. TrackStation itself is still a view model; CommitStore stays
    /// SoA and is never expanded into one such object per row here.
    /// </summary>
    private static TrackCommit FromStore(CommitStore store, int row)
    {
        var parents = new string[store.ParentCount(row)];
        for (var index = 0; index < parents.Length; index++)
        {
            parents[index] = store.Parent(row, index).Oid.ToString();
        }

        return new TrackCommit(
            store.Sha(row).ToString(),
            parents,
            store.Subject(row),
            store.AuthorName(row),
            store.CommitterTime(row));
    }

    /// <summary>Projects a commit read outside the browse window.</summary>
    private static TrackCommit FromRecord(CommitRecord record) =>
        new(
            record.Sha,
            record.Parents.ToArray(),
            record.Subject,
            record.Author.Name,
            record.Committer.Date);

    /// <summary>Small view object used only inside this builder.</summary>
    private sealed record TrackCommit(
        string Sha,
        string[] Parents,
        string Subject,
        string Author,
        DateTimeOffset Time);

    private sealed record BranchView(string Name, string Address, bool IsRemote);
}
