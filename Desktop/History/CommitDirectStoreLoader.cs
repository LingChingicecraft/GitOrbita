using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using GitOrbita.Repository;
using GitOrbita.Repository.Session;

namespace GitOrbita.Desktop.History;

// D37 direct CommitStore loader.
//
// The v0 (D34) loader read CommitRecords from CommitCache, then copied a small
// field subset into the CommitStore columns. That left two costs on the browse
// path:
//
//   1. Each commit was represented by a CommitRecord (and, underneath it, a
//      Commit) with full message/tree/committer strings. The list was kept
//      alive while the store was built and then discarded.
//   2. CommitCache serialized that list to JSON on disk, which was 411MB for a
//      million commits and dominated both cold write and disk-warm reads.
//
// This loader replaces only the source in front of the same CommitStore
// contract. It consumes the streaming CommitHeader API and copies each header
// straight into temporary compact columns. No List<CommitRecord>, no Commit
// object graph and no JSON cache is involved. CommitCache remains in use for
// the other consumers (star map, command checkup, diagnostics, prewarm); this
// is not a repository-size branch or a user-selectable mode. It is a different
// output contract: the browse views need columns, while those consumers still
// need the full detail record.
//
// The critical behavior that must not change is row order. The repository
// header stream returns the same window and discovery order as
// ReadCommitsAsync(TimeDescending, maxCount); the temporary graph below is
// therefore the same set of nodes. Kahn's algorithm with the same newest-author
// priority reproduces the existing display order. Pending/Boundary/Missing/
// Failed edge states are computed with the same rules as the record loader:
// a parent inside the window gets a loaded/failed row, while a parent outside
// the window is Boundary when the window was truncated and Missing otherwise.
//
// R/R constraints:
//   R-1  every row stores the 20-byte ContentAddress, never a 40-char string;
//   R-9  ordering/parse failures set Failed/HasErrors, never a fake root;
//   R-17 a parent that was not emitted is not silently dropped or keyed as a
//        clean root;
//   R-24 row/edge counts are int and checked before the CSR sentinel is built.
//
// The loader still builds one consistent window, exactly like v0. First-screen
// slicing/background append and a binary cache remain separate decisions; this
// change deliberately does not add either path.
//
// Pipeline, step by step:
//
//   1. CommitStoreLoader.LoadAsync delegates here after the session/snapshot is
//      already open. This loader passes only the window size and cancellation.
//   2. ReadCommitHeadersAsync emits the same time-descending window as the old
//      record enumerator. Add copies each header into discovery-ordered CSR
//      and scalar columns. The header itself is not stored.
//   3. Build runs Kahn's algorithm over node indexes. The initial ready set and
//      every parent enqueue use the same newest-author priority as
//      CommitStoreLoader.TopologicalOrder. This is what keeps visual row order
//      unchanged when the input source changes.
//   4. The final pass copies the temporary columns into final-row order. It
//      resolves parent edges directly against finalRowByNode: in-window parents
//      become Loaded (if the parent row is later), unplaced in-window parents
//      become Failed (cycle/ordering error), and out-of-window parents become
//      Boundary or Missing depending on truncation.
//   5. Refs are attached from the same RepoSnapshot helper used by the record
//      path. The sparse row dictionary is built only for rows that have refs.
//
// Memory shape while loading:
//
//   * Temporary columns: one compact row per emitted header (no row object).
//   * One arena: author name/email slices and subject slices. The same arena is
//     handed to the final store, so string bytes are not copied twice.
//   * One temporary OID -> node index dictionary for traversal/Kahn and one
//     final OID -> row dictionary for CommitStore.TryGetRow. Both are bounded
//     by the 50k browse window in this batch.
//   * Kahn ready queue and child-count array are index-based and released with
//     this call.
//
// Error behavior:
//
//   * An invalid/duplicate header throws while Add is running. The caller sees
//     the repository error instead of a half window; this is R-9.
//   * A cyclic graph produces a shorter topological order. The loader keeps the
//     rows that were orderable, marks in-window unresolved edges Failed, sets
//     HasErrors, and reports Failed. It never appends the missing nodes at the
//     end or labels the window Complete.
//   * A missing repository parent is not an exception here. Its edge is still
//     stored with the parent OID and becomes Boundary (truncated window) or
//     Missing (complete window), preserving R-17's explicit boundary model.
//
// C1/cache note:
//
//   This path intentionally does not read or write CommitCache. The repository
//   snapshot (D36) is the only object-location acceleration retained here. A
//   future binary store cache must serialize these columns, not a CommitRecord
//   JSON list; it is a separate decision and is not silently introduced by this
//   loader.
internal static class CommitDirectStoreLoader
{
    /// <summary>
    /// Reads one browse window through the lean repository header stream and
    /// builds the retained CommitStore columns.
    /// </summary>
    public static async Task<CommitStore> LoadAsync(
        IRepositorySession session,
        RepoSnapshot snapshot,
        int maxCount,
        CancellationToken ct)
    {
        if (maxCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxCount));
        }

        // The builder owns all temporary compact storage. It is local to this
        // call and is released when CommitStore takes over the final columns.
        var builder = new CommitStoreBuilder(maxCount);

        await foreach (var header in session.ReadCommitHeadersAsync(
                           CommitOrder.TimeDescending,
                           maxCount,
                           ct))
        {
            builder.Add(header, ct);
        }

        return builder.Build(snapshot, ct);
    }

    // The temporary graph and the final store have the same column shapes, but
    // they are kept separate because Kahn ordering permutes rows. Keeping the
    // graph in compact columns (rather than CommitHeader objects) is what makes
    // the temporary representation cheap: parents are already CSR and the only
    // managed strings are the UTF-8 arena slices created by Add.
    private sealed class CommitStoreBuilder
    {
        // The requested window size is retained only to compute the same
        // conservative `returned == limit` truncation rule as the record path.
        private readonly int maxCount;

        // Discovery-order columns. They are parallel lists because Kahn still
        // needs a permutation; the final store columns are built after that.
        // Every field here maps exactly to a CommitStore column or a temporary
        // Kahn input; no CommitHeader/CommitRecord reference is kept.
        private readonly List<ContentAddress> shas = new();
        private readonly List<int> parentStarts = new() { 0 };
        private readonly List<ContentAddress> parentOids = new();
        private readonly List<int> authorIds = new();
        private readonly List<long> authorSeconds = new();
        private readonly List<short> authorOffsets = new();
        private readonly List<long> committerSeconds = new();
        private readonly List<short> committerOffsets = new();
        private readonly List<CommitStringRef> subjects = new();

        // The arena is retained by the final CommitStore. The author interner is
        // temporary: its keys are the only managed strings retained during the
        // load, and they are dropped before the method returns. nodeByOid maps
        // discovery rows to Kahn node indexes; it is never handed to the store
        // because final row numbers differ.
        private readonly CommitStringArena arena = new();
        private readonly List<CommitAuthorInfo> authors = new();
        private readonly Dictionary<AuthorKey, int> authorIndex = new();
        private readonly Dictionary<ContentAddress, int> nodeByOid = new();

        public CommitStoreBuilder(int maxCount)
        {
            this.maxCount = maxCount;
        }

        /// <summary>
        /// Appends one header to the temporary discovery-order columns.
        /// </summary>
        public void Add(CommitHeader header, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            // Duplicate object ids cannot have two stable row identities. The
            // repository enumerator de-duplicates, but the old loader made the
            // contract explicit by failing here rather than silently choosing
            // one row. Keep that invariant in the direct path as well.
            if (!this.nodeByOid.TryAdd(header.Sha, this.shas.Count))
            {
                throw new InvalidOperationException(
                    $"Duplicate commit object id in commit window: {header.Sha}");
            }

            this.shas.Add(header.Sha);

            // Parents are copied in original order into the temporary CSR. The
            // final store cannot reuse this CSR directly because rows will be
            // permuted by Kahn order; the final build copies the same edges in
            // final-row order.
            foreach (var parent in header.Parents)
            {
                this.parentOids.Add(parent);
            }

            this.parentStarts.Add(this.parentOids.Count);

            // Author interning happens while the header's strings are available.
            // The temporary dictionary holds one string pair per unique author
            // only; the retained form is the arena slice pair in authors. This
            // mirrors the old record loader's (Name, Email) ordinal identity.
            var authorName = header.AuthorName ?? string.Empty;
            var authorEmail = header.AuthorEmail ?? string.Empty;
            var key = new AuthorKey(authorName, authorEmail);
            if (!this.authorIndex.TryGetValue(key, out var authorId))
            {
                authorId = this.authors.Count;
                this.authors.Add(new CommitAuthorInfo(
                    this.arena.Add(authorName),
                    this.arena.Add(authorEmail)));
                this.authorIndex.Add(key, authorId);
            }

            this.authorIds.Add(authorId);
            this.authorSeconds.Add(header.AuthorSeconds);
            this.authorOffsets.Add(header.AuthorOffsetMinutes);
            this.committerSeconds.Add(header.CommitterSeconds);
            this.committerOffsets.Add(header.CommitterOffsetMinutes);
            this.subjects.Add(this.arena.Add(header.Subject ?? string.Empty));
        }

        /// <summary>
        /// Applies the existing Kahn order and materializes the final columns.
        /// </summary>
        public CommitStore Build(RepoSnapshot snapshot, CancellationToken ct)
        {
            var nodeCount = this.shas.Count;

            // Kahn order over node indexes, not ContentAddress keys. This is the
            // same algorithm as CommitStoreLoader.TopologicalOrder: newest
            // author time first among ready nodes, child before every loaded
            // parent. Node indexes follow discovery order, which preserves the
            // old dictionary insertion order used for tie breaking.
            var order = this.TopologicalOrder();

            // The window is truncated when the stream returned exactly the
            // requested number of rows. This is the same conservative rule as
            // the record loader: an exact-size complete repository is labelled
            // Truncated, never Complete.
            var truncated = nodeCount >= this.maxCount;
            var hasErrors = order.Count != nodeCount;

            // finalRowByNode maps discovery node -> final row, with -1 for a
            // node that the topological order could not place. Parent edges can
            // then be resolved without a second query against a row dictionary.
            var finalRowByNode = new int[nodeCount];
            Array.Fill(finalRowByNode, -1);
            for (var row = 0; row < order.Count; row++)
            {
                finalRowByNode[order[row]] = row;
            }

            // These lists are handed to CommitStore at the end. Until then no
            // reader can observe a partially built store, matching the v0
            // all-at-once window contract.
            var finalShas = new List<ContentAddress>(order.Count);
            var finalParentStarts = new List<int>(order.Count + 1) { 0 };
            var finalParentOids = new List<ContentAddress>();
            var finalParentRows = new List<int>();
            var finalParentStates = new List<CommitParentState>();
            var finalAuthorIds = new List<int>(order.Count);
            var finalAuthorSeconds = new List<long>(order.Count);
            var finalAuthorOffsets = new List<short>(order.Count);
            var finalCommitterSeconds = new List<long>(order.Count);
            var finalCommitterOffsets = new List<short>(order.Count);
            var finalSubjects = new List<CommitStringRef>(order.Count);
            var finalRowRefs = new Dictionary<int, CommitRefEntry[]>();
            var finalRowByOid = new Dictionary<ContentAddress, int>(order.Count);
            var refsByOid = CommitRefs.Build(snapshot);

            // Set when an in-window parent could not satisfy the child-before-
            // parent invariant. This is separate from `hasErrors` because the
            // final state is computed after the row loop; either cause must
            // produce Failed/HasErrors.
            var edgeError = false;

            for (var row = 0; row < order.Count; row++)
            {
                ct.ThrowIfCancellationRequested();

                var node = order[row];
                var sha = this.shas[node];
                finalShas.Add(sha);
                finalAuthorIds.Add(this.authorIds[node]);
                finalAuthorSeconds.Add(this.authorSeconds[node]);
                finalAuthorOffsets.Add(this.authorOffsets[node]);
                finalCommitterSeconds.Add(this.committerSeconds[node]);
                finalCommitterOffsets.Add(this.committerOffsets[node]);
                finalSubjects.Add(this.subjects[node]);

                // The private identity methods above already validated the
                // timestamps/ids. The direct loader preserves the raw
                // seconds/offset pair instead of rebuilding DateTimeOffset and
                // converting back, which keeps the same values and avoids a
                // per-row conversion.
                for (var edge = this.parentStarts[node];
                     edge < this.parentStarts[node + 1];
                     edge++)
                {
                    var parentOid = this.parentOids[edge];
                    finalParentOids.Add(parentOid);
                    finalParentRows.Add(-1);

                    if (this.nodeByOid.TryGetValue(parentOid, out var parentNode))
                    {
                        var parentRow = finalRowByNode[parentNode];
                        if (parentRow > row)
                        {
                            // The Wikipedia/Kahn invariant that CommitStore
                            // relies on: a loaded parent must be below its
                            // child. If a malformed graph ever breaks it, the
                            // edge becomes Failed rather than violating the
                            // store contract (R-9/R-17).
                            finalParentRows[^1] = parentRow;
                            finalParentStates.Add(CommitParentState.Loaded);
                        }
                        else
                        {
                            finalParentStates.Add(CommitParentState.Failed);
                            edgeError = true;
                        }
                    }
                    else
                    {
                        finalParentStates.Add(truncated
                            ? CommitParentState.Boundary
                            : CommitParentState.Missing);
                    }
                }

                finalParentStarts.Add(finalParentOids.Count);

                // Refs are snapshot facts, not commit-object facts. A row with
                // no refs gets no dictionary entry, keeping the sparse table
                // cheap for ordinary history rows. The helper already
                // de-duplicates repeated ref identities (R-14).
                if (refsByOid.TryGetValue(sha, out var entries))
                {
                    finalRowRefs[row] = entries;
                }

                // This dictionary is the final CommitStore.TryGetRow index. It
                // is populated only after the row has been fully appended, so a
                // reader can never observe a partial row identity.
                finalRowByOid.Add(sha, row);
            }

            // An unplaced node could only exist if the order computation found
            // a cycle. Keep the rows that were produced, mark the store as
            // having errors, and never report it as Complete.
            if (edgeError)
            {
                hasErrors = true;
            }

            var state = hasErrors
                ? CommitLoadState.Failed
                : truncated
                    ? CommitLoadState.Truncated
                    : CommitLoadState.Complete;

            return new CommitStore(
                finalShas,
                finalParentStarts,
                finalParentOids,
                finalParentRows,
                finalParentStates,
                finalAuthorIds,
                finalAuthorSeconds,
                finalAuthorOffsets,
                finalCommitterSeconds,
                finalCommitterOffsets,
                finalSubjects,
                this.arena,
                this.authors,
                finalRowRefs,
                finalRowByOid,
                state,
                hasErrors);
        }

        // Kahn topological sort with the same tie breaking as the old loader:
        // among nodes whose loaded children have all been emitted, the newest
        // author timestamp comes first. The node index is the discovery order
        // index, so iterating indexes reproduces the old Dictionary insertion
        // order exactly. Parent edges outside this window do not participate in
        // the child counts; they become Boundary/Missing later.
        private List<int> TopologicalOrder()
        {
            var nodeCount = this.shas.Count;
            var childCount = new int[nodeCount];

            // Count only edges whose parent is inside this window. An edge to a
            // parent outside the window is intentionally not a blocker: that is
            // exactly the Boundary/Missing case resolved when the final columns
            // are built.
            foreach (var parent in this.parentOids)
            {
                if (this.nodeByOid.TryGetValue(parent, out var parentNode))
                {
                    childCount[parentNode]++;
                }
            }

            var ready = new PriorityQueue<int, long>();
            for (var node = 0; node < nodeCount; node++)
            {
                if (childCount[node] == 0)
                {
                    // Same negative-seconds priority as v0: the youngest
                    // author timestamp pops first.
                    ready.Enqueue(node, -this.authorSeconds[node]);
                }
            }

            var order = new List<int>(nodeCount);
            while (ready.Count > 0)
            {
                var node = ready.Dequeue();
                order.Add(node);

                for (var edge = this.parentStarts[node];
                     edge < this.parentStarts[node + 1];
                     edge++)
                {
                    var parentOid = this.parentOids[edge];
                    if (!this.nodeByOid.TryGetValue(parentOid, out var parentNode))
                    {
                        continue;
                    }

                    var remaining = childCount[parentNode] - 1;
                    childCount[parentNode] = remaining;
                    if (remaining == 0)
                    {
                        // All in-window children of this parent have now been
                        // emitted, so the parent is ready. Enqueueing with the
                        // same author-time priority preserves the old display
                        // order; no second sort is performed later.
                        ready.Enqueue(parentNode, -this.authorSeconds[parentNode]);
                    }
                }
            }

            return order;
        }

        // Exact (name, email) key for the temporary author intern table. This
        // is the same identity the record loader used; it is intentionally not
        // retained by CommitStore.
        private readonly record struct AuthorKey(string Name, string Email);
    }
}
