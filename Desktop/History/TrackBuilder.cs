using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GitOrbita.Repository;
using GitOrbita.Repository.Structures;
using Repo = GitOrbita.Repository.Repository;

namespace GitOrbita.Desktop.History;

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
/// Metro-style track diagram: one horizontal track per branch, stations at commits,
/// turnouts where branches fork or merge.
/// </summary>
public static class TrackBuilder
{
    private const int MaxStations = 300;
    private const int MaxPerTrack = 80;
    public const double TrackWidth = 240;
    private const double StationSpacing = 58;
    private const double TopMargin = 80;

    public static async Task<TrackDiagram> BuildAsync(string repositoryPath, CancellationToken ct)
    {
        using var repository = await Repo.Factory.OpenStructureAsync(repositoryPath);

        var headName = repository.Head?.Name;

        // Reachable from HEAD: used for the "hide merged" filter.
        var headReachable = new HashSet<ContentAddress>();
        if (repository.Head is { } headTip)
        {
            var headQueue = new Queue<ContentAddress>();
            headQueue.Enqueue(headTip.Head);
            while (headQueue.Count > 0 && headReachable.Count < 5000)
            {
                var reachSha = headQueue.Dequeue();
                if (!headReachable.Add(reachSha))
                {
                    continue;
                }

                var reachCommit = await repository.GetCommitAsync(reachSha);
                if (reachCommit is null)
                {
                    continue;
                }

                foreach (var reachParent in reachCommit.Parents)
                {
                    headQueue.Enqueue(reachParent);
                }
            }
        }

        var headCommitSha = repository.Head?.Head;
        var locals = repository.BranchesAll.Values
            .SelectMany(b => b)
            .Where(b => !b.IsRemote)
            .OrderBy(b => b.Name == headName ? 0 : 1)
            .ThenBy(b => b.Name, StringComparer.Ordinal);
        var remotes = repository.BranchesAll.Values
            .SelectMany(b => b)
            .Where(b => b.IsRemote && !b.Name.EndsWith("/HEAD", StringComparison.Ordinal))
            .OrderBy(b => b.Name, StringComparer.Ordinal);

        var branches = locals.Concat(remotes).ToList();
        var tracks = new List<TrackInfo>(branches.Count);
        var owner = new Dictionary<ContentAddress, int>();
        var stations = new List<TrackStation>();
        var pending = new List<(string OlderSha, int FromTrack, int ToTrack, string NewerSha)>();

        for (var track = 0; track < branches.Count && stations.Count < MaxStations; track++)
        {
            var branch = branches[track];
            var tipCommit = await repository.GetCommitAsync(branch.Head);
            tracks.Add(new TrackInfo
            {
                Name = branch.Name,
                Index = track,
                IsRemote = branch.IsRemote,
                IsMerged = headCommitSha is { } headSha &&
                           !branch.Head.Equals(headSha) &&
                           headReachable.Contains(branch.Head),
                TipTime = tipCommit?.Committer.Date,
            });

            // A branch whose tip is already part of an earlier track still gets its own
            // station (same x) plus a turnout, so every track is visible.
            if (owner.TryGetValue(branch.Head, out var sharedTrack))
            {
                var sharedCommit = await repository.GetCommitAsync(branch.Head);
                if (sharedCommit is not null)
                {
                    stations.Add(new TrackStation
                    {
                        Sha = branch.Head.ToString(),
                        ShortSha = branch.Head.ToString()[..7],
                        Subject = sharedCommit.Subject,
                        Author = sharedCommit.Author.Name,
                        Time = sharedCommit.Committer.Date,
                        Track = track,
                        Parents = sharedCommit.Parents.Select(p => p.ToString()).ToArray(),
                    });
                    pending.Add((branch.Head.ToString(), sharedTrack, track, branch.Head.ToString()));
                }

                continue;
            }

            var sha = branch.Head;
            var steps = 0;
            var lastSha = string.Empty;

            while (steps < MaxPerTrack && stations.Count < MaxStations)
            {
                if (owner.TryGetValue(sha, out var otherTrack))
                {
                    pending.Add((sha.ToString(), otherTrack, track, lastSha));
                    break;
                }

                var commit = await repository.GetCommitAsync(sha);
                if (commit is null)
                {
                    break;
                }

                owner[sha] = track;
                var station = new TrackStation
                {
                    Sha = sha.ToString(),
                    ShortSha = sha.ToString()[..7],
                    Subject = commit.Subject,
                    Author = commit.Author.Name,
                    Time = commit.Committer.Date,
                    Track = track,
                    Parents = commit.Parents.Select(p => p.ToString()).ToArray(),
                };
                stations.Add(station);
                lastSha = station.Sha;
                steps++;

                if (commit.Parents.Count == 0)
                {
                    break;
                }

                sha = commit.Parents[0];
            }
        }

        // X axis is a shared timeline: oldest to newest.
        // Same commit always gets the same x, even when it appears on multiple tracks.
        // Time runs top (newest) to bottom (oldest), matching the swimlane reading order.
        var yBySha = new Dictionary<string, double>(StringComparer.Ordinal);
        var ordered = stations
            .GroupBy(s => s.Sha, StringComparer.Ordinal)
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

        var bySha = stations
            .GroupBy(s => s.Sha, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var turnouts = new List<TrackTurnout>();
        var seen = new HashSet<(int, int, string)>();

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

        // Forks: branch stopped at a commit owned by an earlier track.
        // Reachability from a track's tip, cached per track. Used to decide whether the branch
        // is still diverging (real fork) or already merged into the line it returns to (hint).
        var reachCache = new Dictionary<int, HashSet<ContentAddress>>();

        async Task<HashSet<ContentAddress>> ReachableFromTrackAsync(int track)
        {
            if (reachCache.TryGetValue(track, out var cached))
            {
                return cached;
            }

            var set = new HashSet<ContentAddress>();
            var queue = new Queue<ContentAddress>();
            queue.Enqueue(branches[track].Head);
            while (queue.Count > 0 && set.Count < 5000)
            {
                var sha = queue.Dequeue();
                if (!set.Add(sha))
                {
                    continue;
                }

                var commit = await repository.GetCommitAsync(sha);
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
            // Solid = real fork: this branch still diverges from the line it came from.
            // Dashed = hint: the branch is already merged, its line just returns to the parent.
            var hasOwnStations = stations.Any(s => s.Track == toTrack && s.Sha != olderSha);
            var reachable = await ReachableFromTrackAsync(fromTrack);
            var merged = reachable.Contains(branches[toTrack].Head);
            AddTurnout(olderSha, newerSha, fromTrack, toTrack, hasOwnStations && !merged);
        }

        // Merges: a station whose extra parent lives on another track.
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
}
