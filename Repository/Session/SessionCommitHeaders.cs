using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using GitOrbita.Repository.Internal;

namespace GitOrbita.Repository.Session;

// D37 direct commit-header traversal.
//
// This file is the streaming half of the direct browse loader. It answers the
// same question as ReadCommitsAsync(TimeDescending, maxCount):
//
//   "Which commits are in the browse window, and in what discovery order?"
//
// but yields CommitHeader (the fields CommitStore needs) instead of CommitRecord
// (full body/tree/committer strings). The traversal rules are intentionally the
// same as ReadCommitsAsync so Kahn ordering in the Desktop loader sees the same
// node set and breaks ties the same way. The differences are only in what is
// retained while walking:
//
//   1. The old method kept a Dictionary<ContentAddress, Commit> containing every
//      emitted commit plus all eagerly-loaded parents. Those Commit objects own
//      full message strings and are retained until enumeration ends.
//   2. This method keeps only the parent headers that are queued but not yet
//      emitted. An emitted header is handed to the caller and dropped. For a
//      linear history the pending map therefore holds roughly one entry rather
//      than the entire window.
//   3. Parents of the last emitted record are not prefetched after the limit is
//      reached. The old method performed those reads and then discarded the
//      results when the loop condition failed. Removing that work does not
//      change the emitted window or any row.
//
// The traversal still uses the same PriorityQueue priorities, the same starting
// tips (HEAD then all branches), and the same "visited" de-duplication as the
// record path. Parent headers are only loaded once; the pending map is the
// cache for discovered-but-not-yet-emitted parents. A parent that is already
// visited is skipped because the old Enqueue call was a no-op for exactly that
// case. This preserves discovery order without keeping an object graph.
//
// R/R references for this addition:
//   R-1  object ids stay 20-byte ContentAddress values;
//   R-9  malformed/missing content must fail visibly, not become a fake row;
//   R-17 a missing parent is not turned into a clean root or silent drop;
//   R-24 traversal counts stay int, while timestamps remain long seconds.
//
// No cache or repository-global state is added: one traversal owns its queue,
// visited set and pending map, which is the same per-session lifetime rule C1
// applies to the D36 snapshot.
internal sealed partial class RepositorySession
{
    /// <summary>
    /// Streams the lean commit headers for a browse window. The order and window
    /// selection match <see cref="ReadCommitsAsync"/> for the same arguments;
    /// only the retained field set differs.
    /// </summary>
    public async IAsyncEnumerable<CommitHeader> ReadCommitHeadersAsync(
        CommitOrder order,
        int? maxCount = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var limit = maxCount ?? 2000;

        // visited contains every address that has ever been enqueued. It is the
        // same de-duplication set as the record method and is deliberately not
        // removed after emission: a commit can be referenced by several later
        // children, and re-enqueueing it would duplicate rows.
        var visited = new HashSet<ContentAddress>();

        // pending holds headers that were loaded because a child referenced
        // them, but that have not yet been dequeued. This is the only place the
        // direct path retains commit fields. For a linear chain the frontier is
        // one commit; for a merge-heavy frontier it is bounded by the number of
        // discovered parents, not by the whole window.
        var pending = new Dictionary<ContentAddress, CommitHeader>();
        var queue = new PriorityQueue<ContentAddress, long>();

        void Enqueue(ContentAddress address, DateTimeOffset time)
        {
            if (visited.Add(address))
            {
                // Same priority expression as ReadCommitsAsync: smaller UTC
                // ticks (newer commit) become the more negative priority, so
                // PriorityQueue pops the newest parent first. Initial tips use
                // DateTimeOffset.MinValue, exactly like the record path.
                queue.Enqueue(address, -time.UtcTicks);
            }
        }

        // Keep the exact tip insertion order of the old method: HEAD first, then
        // every branch in the repository's BranchesAll enumeration order. Tie
        // behavior of PriorityQueue depends on insertion order for equal
        // priorities, so changing this would change the Kahn input order.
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
            if (!pending.Remove(sha, out var header))
            {
                // This is a tip, or a commit that was not referenced as a
                // parent by an earlier emitted commit. Read it now; if the
                // object is absent, skip it rather than fabricating a row
                // (R-17). A malformed object propagates as an exception (R-9).
                var loaded = await RepositoryAccessor.ReadCommitHeaderAsync(
                    this.repository, sha, ct);
                if (loaded is null)
                {
                    continue;
                }

                header = loaded.Value;
            }

            yield return header;
            emitted++;

            // The old loop still loaded parents for the final emitted record
            // before testing `emitted < limit`; those reads had no observable
            // effect on the record sequence. Stop before that wasted work.
            // The caller's Boundary/Missing classification is based on the
            // emitted node set and its parent ids, which are already in the
            // header, so this cannot change CommitStore states (R-17).
            if (emitted >= limit)
            {
                yield break;
            }

            foreach (var parent in header.Parents)
            {
                // If the parent was already enqueued, the old code's Enqueue
                // call was a no-op and its cached Commit.Date was never used
                // for the queue priority. Skipping the load is therefore
                // order-equivalent and avoids retaining an initial tip twice.
                if (visited.Contains(parent))
                {
                    continue;
                }

                var loaded = await RepositoryAccessor.ReadCommitHeaderAsync(
                    this.repository, parent, ct);
                if (loaded is null)
                {
                    // Preserve the old behavior for missing parents: they are
                    // not enqueued; the current child still has their OID in
                    // its header, and CommitStoreLoader later marks the edge
                    // Boundary or Missing based on the window state.
                    continue;
                }

                pending.Add(parent, loaded.Value);
                Enqueue(
                    parent,
                    order == CommitOrder.TimeDescending
                        ? DateTimeOffset.FromUnixTimeSeconds(loaded.Value.CommitterSeconds)
                        : DateTimeOffset.MinValue);
            }
        }
    }
}
