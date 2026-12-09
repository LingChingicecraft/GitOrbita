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

        // Everything reachable from HEAD: a branch whose tip is in here is already merged and
        // its line only "returns" to the trunk (dashed), it is not a real fork.
        var headReachable = new HashSet<ContentAddress>();
        if (repository.Head is { } headBranch0)
        {
            var reachQueue = new Queue<ContentAddress>();
            reachQueue.Enqueue(headBranch0.Head);
            while (reachQueue.Count > 0 && headReachable.Count < 5000)
            {
                var reachSha = reachQueue.Dequeue();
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
                    reachQueue.Enqueue(reachParent);
                }
            }
        }

        var headName = repository.Head?.Name;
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
        var pending = new List<(string OlderSha, int FromTrack, int ToTrack, string NewerSha, bool Merged)>();

        for (var track = 0; track < branches.Count && stations.Count < MaxStations; track++)
        {
            var branch = branches[track];
            tracks.Add(new TrackInfo
            {
                Name = branch.Name,
                Index = track,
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
                    pending.Add((branch.Head.ToString(), sharedTrack, track, branch.Head.ToString(), true));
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
                    pending.Add((sha.ToString(), otherTrack, track, lastSha, headReachable.Contains(branch.Head)));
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
        foreach (var (olderSha, fromTrack, toTrack, newerSha, merged) in pending)
        {
            // Real fork only when the branch has its own stations AND its tip is not part of
            // HEAD history; an already-merged branch just "ends" and returns to the trunk.
            var hasOwnStations = stations.Any(s => s.Track == toTrack && s.Sha != olderSha);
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
