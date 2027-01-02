using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using GitOrbita.Repository;
using GitOrbita.Repository.Session;

namespace GitOrbita.Desktop.History;

// The loader has four visible phases, and keeping them separate is what makes
// the parent-edge states trustworthy:
//
// 1. Temporary graph construction
//    Parse every CommitRecord in the window and remember only the parent OIDs
//    and author time needed for ordering. The CommitRecord references are not
//    copied into the store; they disappear with this temporary dictionary.
//
// 2. Topological order
//    The browse graph requires every resolved parent to appear after its child.
//    The old CommitGraphBuilder used Kahn's algorithm with author-time priority;
//    this loader keeps the same order so the flow/track views do not change
//    their visual ordering. If the graph is malformed or cyclic, the resolved
//    order is shorter than the input and the store becomes Failed; the loader
//    does not silently append the missing rows at the end.
//
// 3. Column append
//    Rows are appended in order. Known parents that have not arrived yet become
//    Pending edges and are indexed in a temporary pending map. The parent row,
//    when appended later, patches those edges to Loaded. Parents outside the
//    loaded node set become Boundary when the window is truncated, otherwise
//    Missing. This distinction is the storage-level expression of R-17: absent
//    data is not allowed to look like a clean end of history.
//
// 4. Final state
//    Any Pending edge left after the loop means the parent was in the node set
//    but never made it into the topological order. That is a structural error,
//    so those edges become Failed and the store becomes Failed. The store still
//    contains the rows that were appended, but HasErrors tells readers not to
//    treat the window as complete.
//
// D37 replaces the source for the product browse path: LoadAsync now consumes
// the direct CommitHeader stream implemented in CommitDirectStoreLoader. The
// four-phase record implementation below is retained as LoadFromRecords for
// tests and parity checks; it is no longer called by CommitGraphBuilder or
// TrackBuilder. CommitCache remains in use for other consumers (star map,
// command checkup, diagnostics, prewarm), so both source paths must keep the
// same parent-after-child invariant and the same five parent-edge states.

/// <summary>
/// Builds a CommitStore from the browse commit source.
///
/// LoadAsync uses the direct CommitHeader stream, without a CommitRecord list
/// or CommitCache JSON. LoadFromRecords is the retained record-based path used
/// by tests and parity checks. Both produce the same column contract and Kahn
/// row order; the direct path never retains one object per commit.
/// </summary>
public static class CommitStoreLoader
{
    /// <summary>
    /// Loads one browse window through the direct commit-header stream and
    /// returns a consistent CommitStore. Background append is not part of v0.
    /// </summary>
    // The direct loader no longer needs a repository path or CommitCache: the
    // session already owns the opened repository and the header stream carries
    // only the fields the store needs. Keeping the old path parameter would
    // imply a cache fallback that this path intentionally does not have.
    public static Task<CommitStore> LoadAsync(
        IRepositorySession session,
        RepoSnapshot snapshot,
        int maxCount,
        CancellationToken ct) =>
        CommitDirectStoreLoader.LoadAsync(session, snapshot, maxCount, ct);

    /// <summary>
    /// Pure record-based build path retained for tests and parity checks. The
    /// input list is the current time-descending window; this method applies the
    /// topological order required by the commit-graph contract.
    /// </summary>
    public static CommitStore LoadFromRecords(
        IReadOnlyList<CommitRecord> records,
        RepoSnapshot snapshot,
        int maxCount,
        CancellationToken ct = default)
    {
        if (maxCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxCount));
        }

        ct.ThrowIfCancellationRequested();

        // Phase 1: temporary graph. This is the only place that holds
        // CommitRecord references; the final store keeps only scalar columns
        // and arena slices. Keeping this phase explicit also shows why the
        // store does not need a per-row "record" column.
        //
        // OID parsing is strict here. A malformed record cannot be assigned a
        // stable row identity, so it is better to fail the load than to put a
        // half-invalid row into the browse graph.
        var nodeByOid = new Dictionary<ContentAddress, CommitNode>(records.Count);
        foreach (var record in records)
        {
            ct.ThrowIfCancellationRequested();
            if (!ContentAddress.TryParse(record.Sha, out var oid))
            {
                throw new InvalidOperationException(
                    $"Invalid commit object id in commit record: {record.Sha}");
            }

            if (nodeByOid.ContainsKey(oid))
            {
                // Duplicate rows cannot have two stable row numbers. The
                // upstream enumerator de-duplicates; make that contract
                // explicit instead of silently picking one.
                throw new InvalidOperationException(
                    $"Duplicate commit object id in commit window: {record.Sha}");
            }

            var parents = new ContentAddress[record.Parents.Count];
            for (var index = 0; index < parents.Length; index++)
            {
                if (!ContentAddress.TryParse(record.Parents[index], out var parent))
                {
                    throw new InvalidOperationException(
                        $"Invalid parent object id in commit {record.Sha}: {record.Parents[index]}");
                }

                parents[index] = parent;
            }

            nodeByOid.Add(oid, new CommitNode
            {
                Record = record,
                Parents = parents,
                AuthorTime = record.Author.Date,
            });
        }

        // Phase 2: row order. The old builder produced the same order from the
        // same node set. Do not replace this with a simple author-time sort:
        // a clock-skewed repository can give a parent a newer timestamp than
        // its child, and the lane projection relies on child-before-parent.
        //
        // Keep the current display order (Kahn topological order, newest
        // first). The contract requires every resolved parent to have a larger
        // row number than its child.
        var order = TopologicalOrder(nodeByOid);

        // The browse window is considered truncated when the source returned
        // exactly the requested limit. This is conservative: an exact-size
        // complete repository may be labelled Truncated, never Complete.
        var truncated = records.Count >= maxCount;
        var hasErrors = order.Count != nodeByOid.Count;

        // Phase 3: build the columns. These lists are the column arrays that
        // CommitStore will own. They stay local until the constructor call at
        // the end of the method, which means a reader never sees a partially
        // filled store during v0 (the window is delivered in one snapshot).
        //
        // The per-row column order mirrors CommitStore's fields:
        // sha, parents (CSR), author id, author/committer timestamps, subject,
        // and the sparse ref table. body/tree-root/committer-name are
        // intentionally absent; they are detail or checkup concerns.
        var shas = new List<ContentAddress>(order.Count);
        var parentStarts = new List<int>(order.Count + 1) { 0 };
        var parentOids = new List<ContentAddress>();
        var parentRows = new List<int>();
        var parentStates = new List<CommitParentState>();
        var authorIds = new List<int>(order.Count);
        var authorSeconds = new List<long>(order.Count);
        var authorOffsets = new List<short>(order.Count);
        var committerSeconds = new List<long>(order.Count);
        var committerOffsets = new List<short>(order.Count);
        var subjects = new List<CommitStringRef>(order.Count);
        var arena = new CommitStringArena();
        var authors = new List<CommitAuthorInfo>();
        var authorIndex = new Dictionary<AuthorKey, int>();
        var rowRefs = new Dictionary<int, CommitRefEntry[]>();
        var rowByOid = new Dictionary<ContentAddress, int>(order.Count);

        // Pending maps parent OID -> edge indexes that must be patched when
        // that parent row is appended. The map is intentionally temporary; it
        // is not part of the retained store.
        var pending = new Dictionary<ContentAddress, List<int>>();

        // Refs are an input snapshot concern, not a commit-object concern. The
        // map is sparse and is attached to rows as they are appended.
        //
        // A ref whose commit is outside the loaded window is simply not
        // attached to a row; it must not create a synthetic row or shift the
        // row numbering. This matches the old graph's behavior and keeps the
        // parent-after-child contract intact.
        var refsByOid = CommitRefs.Build(snapshot);

        // Phase 4: append rows. The loop is deliberately written as
        // append-then-resolve: the new row's edges are created first, then the
        // new OID is used to patch edges of earlier children. That ordering is
        // what makes Pending -> Loaded a bounded, explicit state transition.
        foreach (var oid in order)
        {
            ct.ThrowIfCancellationRequested();

            // The node carries the record only during this loop. Once the
            // fields below have been copied, the record is no longer retained
            // by the store.
            var node = nodeByOid[oid];
            var record = node.Record;
            var row = shas.Count;

            shas.Add(oid);

            // Author table: rows keep only the index; names and emails are
            // shared through the UTF-8 arena. Null email maps to empty text,
            // matching the current GraphRow behavior.
            //
            // The author key is local to this load. It is not stored on the
            // CommitStore because the store must not keep managed string
            // keys for every unique author. The arena copy is the retained
            // representation; the key dictionary is released with the method.
            var authorName = record.Author.Name ?? string.Empty;
            var authorEmail = record.Author.MailAddress ?? string.Empty;
            var authorKey = new AuthorKey(authorName, authorEmail);
            if (!authorIndex.TryGetValue(authorKey, out var authorId))
            {
                authorId = authors.Count;
                authors.Add(new CommitAuthorInfo(
                    arena.Add(authorName),
                    arena.Add(authorEmail)));
                authorIndex.Add(authorKey, authorId);
            }

            authorIds.Add(authorId);

            // Git timestamps have second precision and a timezone offset. Keep
            // both instead of flattening to UTC so the UI can preserve the
            // author's original local time.
            var authorDate = record.Author.Date;
            var committerDate = record.Committer.Date;
            authorSeconds.Add(authorDate.ToUnixTimeSeconds());
            authorOffsets.Add(checked((short)(int)authorDate.Offset.TotalMinutes));
            committerSeconds.Add(committerDate.ToUnixTimeSeconds());
            committerOffsets.Add(checked((short)(int)committerDate.Offset.TotalMinutes));

            subjects.Add(arena.Add(record.Subject ?? string.Empty));

            // Parent edges are written in their original order. A parent that
            // is in the loaded node set is Pending until its row is appended;
            // a parent outside the loaded set is Boundary when the browse
            // window stopped, otherwise it is Missing. This preserves the
            // R-17 distinction instead of silently dropping the edge.
            //
            // The parent edge index is global to the parent column. That is
            // what allows the two later patches (existing parent above, and
            // Pending -> Loaded below) to update one scalar without moving
            // rows or rebuilding any per-row array.
            foreach (var parentOid in node.Parents)
            {
                var edge = parentOids.Count;
                parentOids.Add(parentOid);
                parentRows.Add(-1);

                if (rowByOid.TryGetValue(parentOid, out var existingRow))
                {
                    // Defensive path: the topological order should put the
                    // parent after the child, but if a source ever supplies an
                    // already-loaded parent, keep the edge explicit.
                    parentStates.Add(CommitParentState.Loaded);
                    parentRows[edge] = existingRow;
                }
                else if (nodeByOid.ContainsKey(parentOid))
                {
                    parentStates.Add(CommitParentState.Pending);
                    if (!pending.TryGetValue(parentOid, out var edgeList))
                    {
                        edgeList = new List<int>();
                        pending[parentOid] = edgeList;
                    }

                    edgeList.Add(edge);
                }
                else
                {
                    parentStates.Add(truncated
                        ? CommitParentState.Boundary
                        : CommitParentState.Missing);
                }
            }

            parentStarts.Add(parentOids.Count);

            // Refs are attached after the row columns exist. The array comes
            // from the snapshot helper and is already deduplicated; using an
            // array here avoids a per-row List allocation and keeps the sparse
            // ref dictionary cheap for ref-less rows.
            if (refsByOid.TryGetValue(oid, out var entries))
            {
                rowRefs[row] = entries;
            }

            rowByOid.Add(oid, row);

            // The parent row is now present. Patch every child edge that was
            // waiting for this OID. This is the Pending -> Loaded transition;
            // no row is ever moved, only this edge resolution changes.
            //
            // Resolving after adding the row (rather than before) guarantees
            // that Row is always a finished row index. A reader that observes
            // the new Count also observes the patched edges.
            if (pending.TryGetValue(oid, out var waiting))
            {
                foreach (var edge in waiting)
                {
                    parentRows[edge] = row;
                    parentStates[edge] = CommitParentState.Loaded;
                }

                pending.Remove(oid);
            }
        }

        // A pending edge after the loop means its parent was in the node set
        // but never made it into the topological order (for example a cycle).
        // That is an explicit failure, not a silent truncation.
        //
        // Keep the edge and mark it Failed instead of dropping it. Dropping a
        // parent edge would make the commit look like a root commit in the
        // graph, which is the exact silent-loss failure mode R-17 and R-9 are
        // guarding against. The store still exposes the rows that were built,
        // but State/HasErrors force the caller to treat the window as partial.
        if (pending.Count > 0)
        {
            foreach (var waiting in pending.Values)
            {
                foreach (var edge in waiting)
                {
                    parentStates[edge] = CommitParentState.Failed;
                }
            }

            hasErrors = true;
        }

        // The final state has three distinct outcomes:
        //
        // - Complete: every reachable parent inside the requested window was
        //   loaded, and there is no structural error.
        // - Truncated: the browse window stopped the load. Some parents are
        //   Boundary, not Missing, because the caller can later reload with a
        //   larger window.
        // - Failed: ordering/structure was not trustworthy. Rows may still be
        //   displayed for diagnosis, but the window is not complete.
        //
        // This state is distinct from command checkup's ModelComplete. The
        // browse store does not make any claim about content closure, and the
        // checkup window is intentionally a separate consumer.
        var state = hasErrors
            ? CommitLoadState.Failed
            : truncated
                ? CommitLoadState.Truncated
                : CommitLoadState.Complete;

        // Ownership passes to CommitStore here. The local dictionaries (the
        // author intern table, pending edge map, and node graph) are released
        // with this method; the store keeps no reference to them. That is an
        // important memory property: after the method returns, the retained
        // representation is columns plus the row/OID lookup, not a second
        // object graph that happens to be reachable through a dictionary.
        return new CommitStore(
            shas,
            parentStarts,
            parentOids,
            parentRows,
            parentStates,
            authorIds,
            authorSeconds,
            authorOffsets,
            committerSeconds,
            committerOffsets,
            subjects,
            arena,
            authors,
            rowRefs,
            rowByOid,
            state,
            hasErrors);
    }

    /// <summary>
    /// Kahn topological order with the same newest-first tie breaking as the
    /// previous CommitGraphBuilder. The store contract only requires the
    /// resulting parent-after-child invariant; this method preserves the
    /// existing visual order while enforcing that invariant.
    /// </summary>
    private static List<ContentAddress> TopologicalOrder(
        Dictionary<ContentAddress, CommitNode> nodes)
    {
        // childCount is the number of loaded children still waiting for this
        // commit. A commit with zero remaining children is safe to append:
        // every child that will be in this window has already been emitted.
        var childCount = new Dictionary<ContentAddress, int>(nodes.Count);
        foreach (var pair in nodes)
        {
            childCount[pair.Key] = 0;
        }

        // A commit becomes ready after all of its children have been emitted.
        // Only edges to commits inside this window participate; an edge to an
        // outside commit is a Boundary/Missing concern later, not a blocker for
        // the current topological order.
        foreach (var node in nodes.Values)
        {
            foreach (var parent in node.Parents)
            {
                if (childCount.TryGetValue(parent, out var count))
                {
                    childCount[parent] = count + 1;
                }
            }
        }

        // The priority mirrors the old `git log`-style order: among ready
        // commits, the newest author time is shown first. PriorityQueue in
        // .NET uses the smallest priority first, hence the negation.
        var ready = new PriorityQueue<ContentAddress, long>();
        foreach (var pair in childCount)
        {
            if (pair.Value == 0)
            {
                // Negative author time makes the newest root pop first, which
                // matches the old graph's display priority.
                ready.Enqueue(pair.Key, -nodes[pair.Key].AuthorTime.ToUnixTimeSeconds());
            }
        }

        var order = new List<ContentAddress>(nodes.Count);
        while (ready.Count > 0)
        {
            var sha = ready.Dequeue();
            order.Add(sha);

            foreach (var parent in nodes[sha].Parents)
            {
                if (!childCount.TryGetValue(parent, out var count))
                {
                    continue;
                }

                var remaining = count - 1;
                childCount[parent] = remaining;
                if (remaining == 0)
                {
                    ready.Enqueue(parent, -nodes[parent].AuthorTime.ToUnixTimeSeconds());
                }
            }
        }

        return order;
    }

    /// <summary>
    /// Temporary graph node used only while the loader computes row order.
    /// It references the input CommitRecord so the row-building pass can copy
    /// fields into the arena/columns without a second dictionary.
    /// </summary>
    private sealed class CommitNode
    {
        public required CommitRecord Record { get; init; }

        public required ContentAddress[] Parents { get; init; }

        public required DateTimeOffset AuthorTime { get; init; }
    }

    /// <summary>
    /// Exact (name, email) key for author interning. The dictionary is local
    /// to the load and is discarded with the builder; the store keeps only
    /// arena slices.
    /// </summary>
    private readonly record struct AuthorKey(string Name, string Email);
}
