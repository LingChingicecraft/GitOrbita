using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GitOrbita.Repository;
using GitOrbita.Repository.Session;

namespace GitOrbita.Desktop.History;

// CommitGraph is a view over two retained objects: CommitStore (the SoA commit
// columns) and GraphProjection (the derived lane state). It intentionally does
// not own one GraphRow per commit. The UI still consumes GraphRow because the
// existing Avalonia renderer is built around that shape, but GetRow builds a
// row only for the visible range and the small cache below is bounded.
//
// This split is what makes the D34 storage contract meaningful in the UI:
//
// - CommitStore is the only retained owner of commit content. Removing or
//   rebuilding the graph projection does not lose commit data.
// - GraphProjection is the only retained owner of lane/checkpoint data. The
//   renderer uses it to reconstruct LanesBefore/LanesAfter for a visible row.
// - GraphRow is a transient presentation object. Body and committer name are
//   deliberately empty here; CommitDetailPanel loads those fields for the
//   selected commit. Keeping them out of the hot row view avoids storing body
//   text and a second author/committer string for every commit.
// - CommitRefs owns the typed ref -> UI-label conversion. The store keeps
//   (Kind, Name) identity, so a branch literally named "tag: v1" cannot
//   collide with the formatted tag label.
//
// The detail path is deliberately separate from the graph path. LoadRowAsync
// reads the full commit for one row and returns a complete GraphRow; the graph
// row path does not call it. That keeps selection cheap and leaves the heavy
// body/diff work for the one row the user actually opens.
//
// The bounded row cache is not a storage layer. It exists because Avalonia can
// call Render repeatedly for the same viewport (theme changes, selection,
// scroll repaints), and rebuilding the same lane arrays for every paint would
// waste work. Clearing the cache at 256 entries guarantees it can never grow
// into a second full object graph for a million-row window.

public sealed class GraphRow
{
    // The row is a view DTO for the existing Avalonia controls. It is
    // intentionally a class with init-only properties rather than a mutable
    // record because the UI binds these fields directly and never mutates a
    // row after selection. The hot fields are filled from CommitStore; Body
    // and Committer stay empty until the detail path reads one commit.
    //
    // Sha and ShortSha are derived strings. They are part of this view because
    // the renderer selects and labels rows by text, not by row index. The
    // retained store still keeps only the 20-byte address.
    public required string Sha { get; init; }

    public required string ShortSha { get; init; }

    // Subject/author/time are the hot fields the swimlane paints every visible
    // row. They come straight from the store columns; no repository read is
    // needed to draw the list.
    public required string Subject { get; init; }

    public required string Body { get; init; }

    public required string Author { get; init; }

    public required string AuthorEmail { get; init; }

    public required string Committer { get; init; }

    // CommitterTime is needed by the track projection, which orders stations
    // by commit time. Time is the author date used by the flow graph label.
    public required DateTimeOffset CommitterTime { get; init; }

    public required DateTimeOffset Time { get; init; }

    // Lane is the commit's own lane. It is cheap to carry on the view object
    // even though the authoritative lane column lives in GraphProjection.
    public required int Lane { get; init; }

    // LanesBefore/LanesAfter are the only place this view still materializes
    // per-row arrays. They are temporary and only exist for visible rows; the
    // retained lane state lives in GraphProjection's lane column/checkpoints.
    public required string?[] LanesBefore { get; init; }

    public required string?[] LanesAfter { get; init; }

    // Parents and Refs are view strings. Internally the store keeps OIDs and
    // typed refs; converting them here keeps the existing renderer unchanged.
    public required string[] Parents { get; init; }

    public required string[] Refs { get; init; }
}

/// <summary>
/// View over a CommitStore plus its derived GraphProjection.
///
/// The graph no longer owns one GraphRow object per commit. GetRow materializes
/// a row only for the visible range (and keeps a small bounded cache for the
/// current viewport); the retained data is the SoA CommitStore.
/// </summary>
public sealed class CommitGraph
{
    // The UI only draws a viewport of rows. A bounded cache avoids rebuilding
    // the same visible rows on every render without turning the whole window
    // back into a per-row object graph.
    //
    // The cache is cleared wholesale at the limit rather than implementing an
    // LRU: the visible viewport is usually far below the limit, and a wholesale
    // clear is constant-time and easy to reason about. A simple LRU would add
    // bookkeeping without changing the memory bound.
    private const int RowViewCacheLimit = 256;

    // The gate protects the view cache against a render thread and a selection
    // callback looking up the same row concurrently. It is not the store's
    // synchronization: CommitStore is immutable after the loader returns.
    private readonly Dictionary<int, GraphRow> rowViews = new();
    private readonly object rowViewGate = new();

    /// <summary>The retained SoA commit columns.</summary>
    // Store is the source of truth for every row. The graph is a projection:
    // if this view is replaced or rebuilt, the store remains the thing that
    // holds commit identity, parents, times, subjects and refs.
    public required CommitStore Store { get; init; }

    /// <summary>The derived lane projection used to draw the graph.</summary>
    public required GraphProjection Projection { get; init; }

    /// <summary>Number of display rows.</summary>
    public int Count => this.Store.Count;

    /// <summary>Maximum lane count in the projection.</summary>
    public int MaxLanes => this.Projection.MaxLanes;

    /// <summary>Kept for the status line; the store count is the reachable count.</summary>
    public int TotalReachable => this.Store.Count;

    /// <summary>Loading state of the underlying commit window.</summary>
    public CommitLoadState State => this.Store.State;

    /// <summary>
    /// Materializes one display row. This is the compatibility bridge for the
    /// existing Avalonia renderer; it is not the retained commit storage.
    /// </summary>
    // The view may be requested more than once for the same row between paints
    // (selection, theme repaint, scroll). The bounded cache only smooths that
    // repetition; it is deliberately not the authoritative row storage.
    public GraphRow GetRow(int index)
    {
        lock (this.rowViewGate)
        {
            if (this.rowViews.TryGetValue(index, out var cached))
            {
                return cached;
            }
        }

        var row = this.CreateRow(index);

        lock (this.rowViewGate)
        {
            if (this.rowViews.Count >= RowViewCacheLimit)
            {
                this.rowViews.Clear();
            }

            this.rowViews[index] = row;
        }

        return row;
    }

    /// <summary>Looks up a row by full SHA string; returns -1 when not loaded.</summary>
    // Navigation enters through a hex string (star-map double click, command
    // detail link), while the store index is keyed by the 20-byte address.
    // Parse once here and let the store do a value lookup; do not fall back to
    // scanning the row list, which would be O(n) for a million-row window.
    public int FindRow(string sha)
    {
        if (!ContentAddress.TryParse(sha, out var oid))
        {
            return -1;
        }

        return this.Store.TryGetRow(oid, out var row) ? row : -1;
    }

    /// <summary>Builds the transient GraphRow view from columns and projection.</summary>
    // Everything in this method is a copy out of the store or projection. No
    // array created here is stored back; changing the returned row cannot
    // mutate CommitStore. This keeps the view object disposable and makes it
    // safe for the renderer to discard rows after a paint.
    private GraphRow CreateRow(int index)
    {
        var laneState = this.Projection.GetLaneState(index);
        var sha = this.Store.Sha(index).ToString();
        var parents = new string[this.Store.ParentCount(index)];
        for (var parentIndex = 0; parentIndex < parents.Length; parentIndex++)
        {
            // GraphRow keeps parent strings because the renderer and detail
            // panel expect them. This is a view-only conversion; the store
            // itself keeps 20-byte OIDs and never allocates these strings.
            parents[parentIndex] = this.Store.Parent(index, parentIndex).Oid.ToString();
        }

        var refs = this.Store.Refs(index);
        var labels = new string[refs.Count];
        for (var refIndex = 0; refIndex < labels.Length; refIndex++)
        {
            // The store keeps typed ref identity; only this view layer turns
            // it into the labels the existing Avalonia UI displays.
            labels[refIndex] = CommitRefs.Format(refs[refIndex]);
        }

        // Lanes are converted from ContentAddress? values to the nullable
        // string shape used by the old renderer. The conversion is the only
        // place where the view sees hex strings for lane state.
        var lanesBefore = new string?[laneState.LanesBefore.Length];
        for (var laneIndex = 0; laneIndex < lanesBefore.Length; laneIndex++)
        {
            lanesBefore[laneIndex] = laneState.LanesBefore[laneIndex]?.ToString();
        }

        var lanesAfter = new string?[laneState.LanesAfter.Length];
        for (var laneIndex = 0; laneIndex < lanesAfter.Length; laneIndex++)
        {
            lanesAfter[laneIndex] = laneState.LanesAfter[laneIndex]?.ToString();
        }

        return new GraphRow
        {
            Sha = sha,
            ShortSha = sha[..Math.Min(7, sha.Length)],
            Subject = this.Store.Subject(index),
            // Body and committer name are detail fields by contract. The
            // detail panel loads them on demand for the selected row.
            //
            // Do not "fix" this by adding a body column here: that would make
            // every browse row pay for text the user usually never opens, and
            // would double the per-row string cost for a million-row window.
            Body = string.Empty,
            Author = this.Store.AuthorName(index),
            AuthorEmail = this.Store.AuthorEmail(index),
            Committer = string.Empty,
            CommitterTime = this.Store.CommitterTime(index),
            Time = this.Store.AuthorTime(index),
            Lane = laneState.Lane,
            LanesBefore = lanesBefore,
            LanesAfter = lanesAfter,
            Parents = parents,
            Refs = labels,
        };
    }
}

/// <summary>
/// Builds a commit graph from the repository through the CommitStore contract.
/// The old object-per-commit graph is gone; the retained data is now SoA.
/// </summary>
public static class CommitGraphBuilder
{
    // BuildAsync is the only public entry point for a browsing graph. It opens
    // one session/snapshot, delegates all commit-column work to the loader, and
    // then builds the derived lane projection. There is no second path based on
    // repository size: even a tiny repository goes through CommitStore.
    //
    // CommitGraphBuilder is a thin coordinator, not a data owner. It asks
    // CommitStoreLoader for a filled store, then GraphProjection for the derived
    // lane state. The two retained objects are owned by CommitGraph; keeping
    // the builder thin makes it obvious that no hidden object graph lives here.
    public static async Task<CommitGraph> BuildAsync(
        string repositoryPath,
        CancellationToken ct = default)
    {
        var opened = await RepositorySessions.OpenAsync(repositoryPath, ct);
        if (!opened.Succeeded)
        {
            throw new InvalidOperationException(
                $"无法打开仓库：{opened.Error?.Kind}: {opened.Error?.Message}");
        }

        await using var session = opened.Session!;
        var snapshot = await session.ReadSnapshotAsync(ct);

        // D37: the browse window comes from the lean repository header stream.
        // The retained result is CommitStore; no CommitCache JSON or list of
        // CommitRecords is created on this path. The loader keeps the existing
        // window and Kahn row order; this builder only constructs the derived
        // lane projection afterwards.
        var store = await CommitStoreLoader.LoadAsync(
            session,
            snapshot,
            SharedLimits.BrowseWindowCommits,
            ct);

        // The projection is pure derived state. It is built after the store is
        // complete so it can never depend on a half-filled column; if it is
        // discarded later, the store's commit data is unaffected.
        var projection = GraphProjection.Build(store);
        return new CommitGraph
        {
            Store = store,
            Projection = projection,
        };
    }

    /// <summary>
    /// Loads one full commit row for the detail panel. This is the lazy detail
    /// path: commit subjects/refs come from the store view, while body,
    /// committer name and author email are loaded here.
    /// </summary>
    // This path is intentionally outside CommitStore. Body text can be large
    // and is only needed for the selected commit; making it a hot column would
    // tax every browsed row. A future CommitDetailSource can move this method
    // behind an interface without changing the store columns.
    public static async Task<GraphRow?> LoadRowAsync(
        string repositoryPath, string commitSha, CancellationToken ct)
    {
        var opened = await RepositorySessions.OpenAsync(repositoryPath, ct);
        if (!opened.Succeeded)
        {
            return null;
        }

        await using var session = opened.Session!;
        var record = await session.ReadCommitAsync(commitSha, ct);
        if (record is null)
        {
            // R-17: a missing commit is a missing detail, not a synthetic empty
            // commit. Returning null keeps the caller free to show the "not in
            // current range" state without fabricating fields.
            return null;
        }

        // Refs are resolved from a fresh snapshot for this single row. The
        // detail path is rare enough that reusing the graph's ref map is not
        // worth carrying a store reference into this low-level helper.
        var snapshot = await session.ReadSnapshotAsync(ct);
        var refs = CommitRefs.Build(snapshot);
        var labels = Array.Empty<string>();

        if (ContentAddress.TryParse(record.Sha, out var oid) &&
            refs.TryGetValue(oid, out var entries))
        {
            labels = new string[entries.Length];
            for (var index = 0; index < entries.Length; index++)
            {
                labels[index] = CommitRefs.Format(entries[index]);
            }
        }

        // This is the only GraphRow path that fills Body and Committer. The
        // graph path intentionally leaves those empty to avoid retaining
        // detail text for every browsed row.
        //
        // Lane is zero here because the detail row is not rendered as part of
        // the swimlane; LanesBefore/LanesAfter are empty for the same reason.
        // The detail panel only needs identity, metadata, parents and refs.
        return new GraphRow
        {
            Sha = record.Sha,
            ShortSha = record.Sha[..Math.Min(7, record.Sha.Length)],
            Subject = record.Subject,
            Body = record.Body,
            Author = record.Author.Name,
            AuthorEmail = record.Author.MailAddress ?? string.Empty,
            Committer = record.Committer.Name,
            CommitterTime = record.Committer.Date,
            Time = record.Author.Date,
            Lane = 0,
            LanesBefore = Array.Empty<string?>(),
            LanesAfter = Array.Empty<string?>(),
            Parents = record.Parents.ToArray(),
            Refs = labels,
        };
    }
}
