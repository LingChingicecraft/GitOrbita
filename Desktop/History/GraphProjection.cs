using System;
using System.Collections.Generic;
using GitOrbita.Repository;

namespace GitOrbita.Desktop.History;

// GraphProjection is the "graph system" over CommitStore. It exists because a
// commit store should not grow UI-specific lane arrays just to let one view
// draw a graph. Keeping the two separate has three practical consequences:
//
// - The store can be cached/serialized without depending on the lane algorithm.
//   If lane assignment changes, the projection is discarded and rebuilt while
//   the row columns remain valid.
// - Single-branch repositories do not pay for per-row LanesBefore/LanesAfter
//   arrays. The lane column is still present, but it is one int per row.
// - A future background loader can append rows and leave pending parent edges
//   open without rewriting the graph's source of truth. The projection replay
//   treats a Pending parent as a lane that is still waiting.
//
// The lane algorithm is intentionally the same as the old CommitGraphBuilder:
// walk rows in topological order, reuse an open lane for a commit OID or take
// the first free slot, then place the first loaded/pending parent in that lane
// and open extra lanes for additional parents. Pending is included here on
// purpose: if the parent will be loaded later, its lane must stay open through
// the intervening rows. Boundary, Missing and Failed close the lane because no
// parent row is coming.
//
// The old implementation stored LanesBefore and LanesAfter arrays on every
// GraphRow. For a million rows that is millions of small arrays, which is the
// main object-graph cost this design is trying to remove. Here the build pass
// records only the lane column and a checkpoint every 1024 rows. A visible row
// is reconstructed by replaying from its nearest checkpoint; a typical viewport
// requests only a few dozen rows, so this costs far less than retaining the
// arrays for the entire window. Checkpoints are a constant-size copy of the
// lane state and are bounded by the number of open lanes, not by row count.
//
// The projection owns no commit content. It is deliberately rebuildable state:
// deleting it loses only drawing information, never a commit.

/// <summary>
/// Lane state for one visible row. The arrays are temporary view data; they
/// are never retained for the whole store.
/// </summary>
public readonly struct GraphLaneState
{
    public GraphLaneState(int lane, ContentAddress?[] lanesBefore, ContentAddress?[] lanesAfter)
    {
        this.Lane = lane;
        this.LanesBefore = lanesBefore;
        this.LanesAfter = lanesAfter;
    }

    /// <summary>The lane occupied by the commit itself.</summary>
    public int Lane { get; }

    /// <summary>Lane contents before this commit (up to and including its lane).</summary>
    public ContentAddress?[] LanesBefore { get; }

    /// <summary>Lane contents after this commit's parent edges are applied.</summary>
    public ContentAddress?[] LanesAfter { get; }
}

/// <summary>
/// Derived swimlane projection over a CommitStore.
///
/// This is deliberately not part of CommitStore. Commit rows answer "what
/// commits do we have"; GraphProjection answers "where are they drawn". If the
/// lane algorithm changes, this projection can be discarded and rebuilt.
/// </summary>
public sealed class GraphProjection
{
    // A checkpoint every 1024 rows bounds replay work for a visible row while
    // keeping checkpoint memory small compared with a per-row lane array.
    private const int CheckpointInterval = 1024;

    // The checkpoint array is indexed by row / CheckpointInterval. Build adds
    // a checkpoint at every multiple, including row zero, so GetLaneState never
    // has to search for its starting state.
    private readonly CommitStore store;
    private readonly int[] laneByRow;
    private readonly LaneCheckpoint[] checkpoints;

    /// <summary>Maximum lane count seen in this projection.</summary>
    // This is a dimension used by the renderer for horizontal sizing. It is
    // computed from the same before/after rule as the old graph: the maximum
    // of the commit's lane+1 and the lane state after its parents are applied.
    public int MaxLanes { get; }

    private GraphProjection(
        CommitStore store,
        int[] laneByRow,
        LaneCheckpoint[] checkpoints,
        int maxLanes)
    {
        this.store = store;
        this.laneByRow = laneByRow;
        this.checkpoints = checkpoints;
        this.MaxLanes = maxLanes;
    }

    /// <summary>Builds the lane column and checkpoints from a commit store.</summary>
    // The build pass is deliberately allocation-light for the row itself: it
    // computes the lane integer and updates the mutable lane list, but does not
    // create LanesBefore/LanesAfter arrays. Those arrays are created only when
    // the view asks for a specific visible row.
    public static GraphProjection Build(CommitStore store)
    {
        if (store.Count == 0)
        {
            return new GraphProjection(
                store,
                Array.Empty<int>(),
                Array.Empty<LaneCheckpoint>(),
                0);
        }

        var laneByRow = new int[store.Count];
        // Avoid `Count + Interval - 1` here: the R-24 lesson is to keep large
        // count arithmetic from overflowing before runtime even starts. One
        // extra slot of capacity is harmless.
        var checkpointList = new List<LaneCheckpoint>(
            (store.Count / CheckpointInterval) + 1);

        // lanes is the mutable lane state carried from row to row. It stores
        // the parent OID that each open lane is waiting for.
        var lanes = new List<ContentAddress?>();
        var maxLanes = 0;

        for (var row = 0; row < store.Count; row++)
        {
            // Checkpoints are a copy of the mutable lane state, not a copy of
            // the commit row. This is the key memory tradeoff: visible rows pay
            // replay time, while the retained memory is O(checkpoints * lanes).
            if (row % CheckpointInterval == 0)
            {
                // The checkpoint is the lane state BEFORE this row. Replaying
                // from it reproduces the same before/after pair as the build.
                //
                // Copying the list here is O(open lanes), not O(rows). The
                // checkpoint is the only place where lane state is retained
                // beyond the single mutable list used by the build pass.
                checkpointList.Add(new LaneCheckpoint(row, lanes.ToArray()));
            }

            // FindLane returns the existing lane for this commit, the first
            // free lane, or a newly appended lane. This is the same decision
            // the old AssignLanes made with List.IndexOf/IndexOf(null).
            var lane = FindLane(lanes, store.Sha(row));
            laneByRow[row] = lane;

            // UpdateLanes applies this commit's parent edges. It also handles
            // the merge-edge deduplication and trims trailing null lanes, so
            // the next row sees exactly the same state as the old builder.
            UpdateLanes(store, row, lanes, lane);

            // MaxLanes is the maximum of LanesBefore.Length and
            // LanesAfter.Length over all rows, matching the old graph.
            maxLanes = Math.Max(maxLanes, Math.Max(lane + 1, lanes.Count));
        }

        return new GraphProjection(
            store,
            laneByRow,
            checkpointList.ToArray(),
            maxLanes);
    }

    /// <summary>
    /// Returns the lane column entry for a row without rebuilding its full
    /// before/after arrays. This is useful for tests and future fast paths.
    /// </summary>
    public int Lane(int row) => this.laneByRow[row];

    /// <summary>
    /// Reconstructs LanesBefore/LanesAfter for one visible row by replaying
    /// from the nearest checkpoint. Only visible rows pay this cost.
    /// </summary>
    // This method deliberately allocates the two arrays it returns. They are
    // transient view objects: CommitGraph converts them to strings and the
    // caller paints them; they are never stored back into CommitStore. The
    // replay itself mutates a private List, so two calls are independent.
    public GraphLaneState GetLaneState(int row)
    {
        if ((uint)row >= (uint)this.store.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(row));
        }

        var checkpoint = this.checkpoints[row / CheckpointInterval];
        var lanes = new List<ContentAddress?>(checkpoint.Lanes);

        // Replay from the checkpoint row to the requested row. The rows
        // before the checkpoint are irrelevant: the checkpoint already
        // contains their net lane state. This is why the projection can
        // answer a deep-scroll request without touching every earlier row.
        //
        // The replay mutates only this local list. The checkpoint itself is an
        // immutable array and is never written back, which keeps repeated
        // viewport renders deterministic.
        for (var current = checkpoint.Row; current <= row; current++)
        {
            var lane = FindLane(lanes, this.store.Sha(current));

            if (current == row)
            {
                // The current graph stores only lanes up to and including the
                // commit's own lane in LanesBefore. Keep that shape so the
                // renderer draws the same vertical segments as before.
                //
                // Do not return the mutable `lanes` list: the returned arrays
                // are view data and must not alias the replay state used by
                // the next call.
                var before = new ContentAddress?[lane + 1];
                for (var index = 0; index <= lane; index++)
                {
                    before[index] = lanes[index];
                }

                UpdateLanes(this.store, current, lanes, lane);
                return new GraphLaneState(lane, before, lanes.ToArray());
            }

            UpdateLanes(this.store, current, lanes, lane);
        }

        // The loop always returns at current == row because the checkpoint row
        // is <= row. This throw is a defensive guard against a corrupted
        // checkpoint table, not an expected runtime path.
        throw new InvalidOperationException("The requested row was not reached.");
    }

    /// <summary>
    /// Finds the lane currently carrying this commit OID. If the commit is not
    /// already an open lane, reuse the first free slot or append a new one.
    /// </summary>
    // The linear scans are intentional for v0. The number of open lanes is the
    // number of simultaneously active branches, not the number of commits; for
    // a single branch this list has length one. Avoiding a dictionary here is
    // more valuable than optimizing a small list on every row.
    private static int FindLane(List<ContentAddress?> lanes, ContentAddress sha)
    {
        // First choice: the commit is already an open lane. This happens for
        // every non-tip commit reached from a descendant's parent edge.
        for (var index = 0; index < lanes.Count; index++)
        {
            if (lanes[index] is { } value && value.Equals(sha))
            {
                return index;
            }
        }

        // Second choice: reuse the first closed slot. This keeps lane columns
        // compact after branches merge or end instead of always appending.
        for (var index = 0; index < lanes.Count; index++)
        {
            if (lanes[index] is null)
            {
                return index;
            }
        }

        // Third choice: the commit is a new tip / new branch; open one lane at
        // the far right. The next UpdateLanes call will attach its parent.
        lanes.Add(null);
        return lanes.Count - 1;
    }

    /// <summary>
    /// Applies one commit's parent edges to the lane state. Pending parents are
    /// included because the background loader may append them later; Boundary,
    /// Missing, and Failed parents close the lane.
    /// </summary>
    private static void UpdateLanes(
        CommitStore store,
        int row,
        List<ContentAddress?> lanes,
        int lane)
    {
        // The first parent is the one that continues the commit's own lane.
        // Starting at index 0 and stopping at the first loaded/pending edge
        // mirrors the old `FirstOrDefault(p => nodes.ContainsKey(p))` rule.
        var parentCount = store.ParentCount(row);

        ContentAddress? firstParent = null;
        for (var index = 0; index < parentCount; index++)
        {
            var edge = store.Parent(row, index);

            // Pending is included because the parent OID is already a real
            // edge: the background loader may append that row later. Boundary,
            // Missing and Failed are terminal for this window, so the lane
            // must close rather than point at a row that will never arrive.
            if (edge.State is CommitParentState.Loaded or CommitParentState.Pending)
            {
                firstParent = edge.Oid;
                break;
            }
        }

        lanes[lane] = firstParent;

        // Additional parents open additional lanes directly to the right of
        // the commit lane, unless they already have a lane. The index starts
        // at 1 to mirror the old builder: parent 0 is the lane we just set,
        // and later parents are inserted immediately after it.
        for (var index = 1; index < parentCount; index++)
        {
            var edge = store.Parent(row, index);
            if (edge.State is not (CommitParentState.Loaded or CommitParentState.Pending))
            {
                continue;
            }

            if (ContainsLane(lanes, edge.Oid))
            {
                continue;
            }

            lanes.Insert(lane + 1, edge.Oid);
        }

        // A merge can point to a parent already carried by another lane; do
        // not draw the same first-parent lane twice. The old algorithm
        // cleared the first lane when its first parent was already present
        // elsewhere; keep that behavior exactly so the screenshot does not
        // change for merge-heavy histories.
        if (firstParent is { } parent && CountLane(lanes, parent) > 1)
        {
            lanes[lane] = null;
        }

        // Trailing nulls carry no information and would otherwise make the
        // lane count grow forever when a branch closes. Removing them is also
        // what makes the next FindLane reuse a free slot instead of appending.
        while (lanes.Count > 0 && lanes[^1] is null)
        {
            lanes.RemoveAt(lanes.Count - 1);
        }
    }

    // These two helpers are kept explicit instead of using LINQ so the hot
    // lane loop does not allocate delegates or enumerators. Lane count is the
    // number of open branches, which is typically tiny, so linear scans are
    // cheaper than maintaining a second OID map for this mutable list.
    private static bool ContainsLane(List<ContentAddress?> lanes, ContentAddress value)
    {
        for (var index = 0; index < lanes.Count; index++)
        {
            if (lanes[index] is { } current && current.Equals(value))
            {
                return true;
            }
        }

        return false;
    }

    private static int CountLane(List<ContentAddress?> lanes, ContentAddress value)
    {
        var count = 0;
        for (var index = 0; index < lanes.Count; index++)
        {
            if (lanes[index] is { } current && current.Equals(value))
            {
                count++;
            }
        }

        return count;
    }

    /// <summary>
    /// Lane state at a checkpoint row. Lanes is a copy taken before that row
    /// is processed, so replay starts from the same state as the build.
    /// </summary>
    // Checkpoints are the only retained lane history. They are immutable
    // arrays and are never mutated after Build returns. A checkpoint index is
    // simply row / CheckpointInterval, so locating one is O(1) and does not
    // need a binary search.
    private sealed class LaneCheckpoint
    {
        public LaneCheckpoint(int row, ContentAddress?[] lanes)
        {
            this.Row = row;
            this.Lanes = lanes;
        }

        public int Row { get; }

        public ContentAddress?[] Lanes { get; }
    }
}
