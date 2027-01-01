using System;
using System.Collections.Generic;
using System.Text;
using GitOrbita.Repository;

namespace GitOrbita.Desktop.History;

// CommitStore is the first D34 implementation. It is a retained column store
// for browsing, not a collection of per-commit objects. The comments in this
// file are part of the contract: future loaders may append rows and resolve
// Pending parent edges, but they must keep the column meanings and the
// parent-after-child row-order invariant stable.
//
// The main reason the store is split into columns is memory behavior. A large
// repository has three expensive dimensions at once: managed objects, managed
// strings, and variable-length arrays. Keeping the hot columns in parallel
// Lists and variable strings in a UTF-8 arena removes all three per row. The
// UI still gets GraphRow objects, but only as transient views for visible rows;
// those views are created by CommitGraph, not retained by this store.
//
// Parent edges are the only mutable part of an appended row. When a child row
// is appended its parents are usually not loaded yet, because the loader walks
// from newest to oldest. The store keeps those edges Pending and patches their
// row number when the parent row is appended. Patching an edge does not move
// the row and does not change the child's content. This is what allows a
// future background loader to append older rows without renumbering the
// already-visible prefix.
//
// D34 deliberately leaves body, committer name and tree root out of the hot
// columns. They are detail/checkup fields: the detail panel reads them from the
// repository on demand, and the command checkup keeps its own window. This
// keeps a million-row browse window focused on what the flow/track views need.

/// <summary>
/// The lifecycle of a commit store.
///
/// Complete means the loader exhausted the reachable set. Truncated means it
/// intentionally stopped at the browse window. Loading/Cancelled are reserved
/// for the future background loader; v0 builds one consistent window at a time.
/// </summary>
public enum CommitLoadState : byte
{
    /// <summary>The store is still being filled (future background loader).</summary>
    Loading,

    /// <summary>The reachable set was exhausted.</summary>
    Complete,

    /// <summary>The browse window stopped the load; more commits may exist.</summary>
    Truncated,

    /// <summary>A required row/edge could not be loaded or ordered.</summary>
    Failed,

    /// <summary>The load was cancelled; existing rows remain readable.</summary>
    Cancelled,
}

/// <summary>
/// The state of a parent edge. Pending and Boundary must stay separate because
/// only Pending may later become Loaded. Missing and Failed must stay separate
/// because one is a repository fact and the other is an I/O/parse failure.
/// </summary>
public enum CommitParentState : byte
{
    /// <summary>The parent OID is known, but its row has not been appended yet.</summary>
    Pending,

    /// <summary>The parent row exists; Row is a valid greater-than-child index.</summary>
    Loaded,

    /// <summary>The browse window stopped before this parent; this window will not load it.</summary>
    Boundary,

    /// <summary>The repository supplied no object for this parent (for example a shallow boundary).</summary>
    Missing,

    /// <summary>Reading or parsing the parent failed; this must not look like a clean boundary.</summary>
    Failed,
}

/// <summary>
/// The canonical identity of a ref attached to a commit. Presentation text is
/// intentionally not stored here; CommitRefs.Format owns the UI spelling.
/// </summary>
public enum CommitRefKind : byte
{
    /// <summary>The symbolic HEAD label, rendered only when the branch name is known.</summary>
    Head,

    /// <summary>A local branch name.</summary>
    LocalBranch,

    /// <summary>A remote-tracking branch name, rendered with the "remotes/" prefix.</summary>
    RemoteBranch,

    /// <summary>A tag name, rendered with the "tag: " prefix.</summary>
    Tag,
}

/// <summary>
/// A slice inside the chunked UTF-8 arena. A single string never crosses a
/// chunk boundary, so reading one string is a single decode operation.
/// </summary>
public readonly record struct CommitStringRef(int Chunk, int Offset, int Length);

/// <summary>
/// A Git timestamp stored in its original form: Unix seconds plus the author's
/// timezone offset. This preserves the offset shown by the current UI instead
/// of flattening it to UTC.
/// </summary>
public readonly record struct CommitTimestamp(long Seconds, short OffsetMinutes)
{
    /// <summary>Rebuilds a DateTimeOffset with the original timezone offset.</summary>
    public DateTimeOffset ToDateTimeOffset()
    {
        // Git sends whole-minute offsets; DateTimeOffset accepts +/-14 hours.
        // The repository reader has already validated the commit timestamp.
        var offset = TimeSpan.FromMinutes(this.OffsetMinutes);
        return DateTimeOffset.FromUnixTimeSeconds(this.Seconds).ToOffset(offset);
    }
}

/// <summary>
/// One parent edge. Row is -1 until the parent is resolved. The edge is the
/// only row-owned data allowed to change after the row is appended.
/// </summary>
public readonly record struct CommitParentEdge(
    ContentAddress Oid,
    int Row,
    CommitParentState State);

/// <summary>
/// One author-table entry. Author names and emails are shared through the
/// arena; a row only keeps the table index.
/// </summary>
public readonly record struct CommitAuthorInfo(CommitStringRef Name, CommitStringRef Email);

/// <summary>
/// A typed ref entry. Identity is (Kind, Name); the UI formats it later.
/// </summary>
public readonly record struct CommitRefEntry(CommitRefKind Kind, string Name);

/// <summary>
/// Chunked UTF-8 string arena shared by subjects and author names/emails.
///
/// The arena exists to avoid millions of managed string objects and millions
/// of small arrays. One string is always stored in one chunk, which keeps
/// lookup simple and prevents a string from spanning chunks.
/// </summary>
internal sealed class CommitStringArena
{
    // 1 MiB chunks are large enough to amortize allocation but small enough
    // that a single oversized subject does not force a huge contiguous array.
    private const int ChunkSize = 1 << 20;

    private readonly List<byte[]> chunks = new();
    private int currentOffset;

    /// <summary>Stores a string and returns a stable chunk/offset/length slice.</summary>
    public CommitStringRef Add(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            // Empty strings are represented by the default ref and decoded
            // without touching the arena, so they do not allocate a chunk.
            return default;
        }

        var byteCount = Encoding.UTF8.GetByteCount(value);

        // Start a new chunk when the current one cannot fit the whole string.
        // The check avoids offset + length overflow and never splits a string.
        if (this.chunks.Count == 0 || this.currentOffset > this.chunks[^1].Length - byteCount)
        {
            this.chunks.Add(new byte[Math.Max(ChunkSize, byteCount)]);
            this.currentOffset = 0;
        }

        var chunkIndex = this.chunks.Count - 1;
        var chunk = this.chunks[chunkIndex];
        var offset = this.currentOffset;
        Encoding.UTF8.GetBytes(value, 0, value.Length, chunk, offset);
        this.currentOffset += byteCount;
        return new CommitStringRef(chunkIndex, offset, byteCount);
    }

    /// <summary>Decodes a slice previously returned by Add.</summary>
    public string Get(in CommitStringRef reference)
    {
        if (reference.Length == 0)
        {
            return string.Empty;
        }

        return Encoding.UTF8.GetString(
            this.chunks[reference.Chunk],
            reference.Offset,
            reference.Length);
    }
}

/// <summary>
/// The commit storage contract for browsing (flow graph and track graph).
///
/// This type is a column store, not a list of CommitRecord/GraphRow objects.
/// The v0 builder creates one consistent snapshot window. The data contract is
/// still append-oriented: future loaders may append rows and resolve Pending
/// parent edges, but they must never insert or reorder an existing row.
/// </summary>
public sealed class CommitStore
{
    // The retained data is exactly these parallel columns. A row is an index
    // into every one of them; there is no row object and no per-row string
    // array. The parent column is CSR: parentStarts[row]..parentStarts[row+1]
    // is a slice of parentOids/parentRows/parentStates. CSR keeps multi-parent
    // merges compact and makes the per-row parent count O(1).
    //
    // Parent rows are resolved after the child row is appended. The edge is
    // the only field that can change for an existing row; the row's sha,
    // author, timestamps, subject and refs are immutable after append.
    //
    // Author names/emails are interned in the author table and row entries
    // store only an int index. Subjects are per-row slices in the same UTF-8
    // arena. This is deliberate: author strings repeat heavily in real
    // repositories while subjects do not, and both would otherwise create one
    // managed object per row.
    private readonly List<ContentAddress> shas;
    private readonly List<int> parentStarts;
    private readonly List<ContentAddress> parentOids;
    private readonly List<int> parentRows;
    private readonly List<CommitParentState> parentStates;
    private readonly List<int> authorIds;
    private readonly List<long> authorSeconds;
    private readonly List<short> authorOffsets;
    private readonly List<long> committerSeconds;
    private readonly List<short> committerOffsets;
    private readonly List<CommitStringRef> subjects;
    private readonly CommitStringArena strings;
    private readonly List<CommitAuthorInfo> authors;
    private readonly Dictionary<int, CommitRefEntry[]> refsByRow;
    private readonly Dictionary<ContentAddress, int> rowByOid;

    /// <summary>The number of committed rows. It is the row-index upper bound.</summary>
    public int Count => this.shas.Count;

    /// <summary>Whether the loaded window is complete, truncated, or failed.</summary>
    public CommitLoadState State { get; }

    /// <summary>True when at least one row/edge/read error must be surfaced.</summary>
    public bool HasErrors { get; }

    /// <summary>
    /// Owns the column arrays created by CommitStoreLoader. The constructor is
    /// internal so callers cannot assemble a half-resolved store by accident.
    /// </summary>
    // Construction performs one structural check: the CSR start array must
    // have one entry per row plus the sentinel. The loader is responsible for
    // the other invariants (stable OIDs, valid row ranges, parent ordering);
    // those are checked while the loader builds the columns, where the source
    // data is still available to produce a useful error.
    internal CommitStore(
        List<ContentAddress> shas,
        List<int> parentStarts,
        List<ContentAddress> parentOids,
        List<int> parentRows,
        List<CommitParentState> parentStates,
        List<int> authorIds,
        List<long> authorSeconds,
        List<short> authorOffsets,
        List<long> committerSeconds,
        List<short> committerOffsets,
        List<CommitStringRef> subjects,
        CommitStringArena strings,
        List<CommitAuthorInfo> authors,
        Dictionary<int, CommitRefEntry[]> refsByRow,
        Dictionary<ContentAddress, int> rowByOid,
        CommitLoadState state,
        bool hasErrors)
    {
        if (parentStarts.Count != shas.Count + 1)
        {
            throw new ArgumentException("Parent starts must have Count + 1 entries.");
        }

        this.shas = shas;
        this.parentStarts = parentStarts;
        this.parentOids = parentOids;
        this.parentRows = parentRows;
        this.parentStates = parentStates;
        this.authorIds = authorIds;
        this.authorSeconds = authorSeconds;
        this.authorOffsets = authorOffsets;
        this.committerSeconds = committerSeconds;
        this.committerOffsets = committerOffsets;
        this.subjects = subjects;
        this.strings = strings;
        this.authors = authors;
        this.refsByRow = refsByRow;
        this.rowByOid = rowByOid;
        this.State = state;
        this.HasErrors = hasErrors;
    }

    /// <summary>Returns the full 20-byte object id for a row.</summary>
    public ContentAddress Sha(int row) => this.shas[row];

    /// <summary>Returns how many parent edges the row has.</summary>
    public int ParentCount(int row) =>
        this.parentStarts[row + 1] - this.parentStarts[row];

    /// <summary>Returns one parent edge in original parent order.</summary>
    public CommitParentEdge Parent(int row, int index)
    {
        var edge = this.parentStarts[row] + index;
        return new CommitParentEdge(
            this.parentOids[edge],
            this.parentRows[edge],
            this.parentStates[edge]);
    }

    /// <summary>Raw author timestamp (Unix seconds + original offset).</summary>
    public CommitTimestamp AuthorTimestamp(int row) =>
        new(this.authorSeconds[row], this.authorOffsets[row]);

    /// <summary>Raw committer timestamp (Unix seconds + original offset).</summary>
    public CommitTimestamp CommitterTimestamp(int row) =>
        new(this.committerSeconds[row], this.committerOffsets[row]);

    /// <summary>Author time as a DateTimeOffset, preserving the original offset.</summary>
    public DateTimeOffset AuthorTime(int row) => this.AuthorTimestamp(row).ToDateTimeOffset();

    /// <summary>Committer time as a DateTimeOffset, preserving the original offset.</summary>
    public DateTimeOffset CommitterTime(int row) => this.CommitterTimestamp(row).ToDateTimeOffset();

    /// <summary>Author display name, decoded from the shared arena.</summary>
    public string AuthorName(int row) =>
        this.strings.Get(this.authors[this.authorIds[row]].Name);

    /// <summary>Author email, decoded from the shared arena.</summary>
    public string AuthorEmail(int row) =>
        this.strings.Get(this.authors[this.authorIds[row]].Email);

    /// <summary>Normalized commit subject, decoded from the shared arena.</summary>
    public string Subject(int row) => this.strings.Get(this.subjects[row]);

    /// <summary>
    /// Sparse ref lookup. Most rows have no refs, so the backing storage is a
    /// dictionary of row arrays rather than a per-row string array.
    /// </summary>
    // The array is shared but immutable after construction. Callers receive a
    // read-only view, so the sparse dictionary cannot be mutated through the
    // returned list.
    public IReadOnlyList<CommitRefEntry> Refs(int row) =>
        this.refsByRow.TryGetValue(row, out var entries)
            ? entries
            : Array.Empty<CommitRefEntry>();

    /// <summary>
    /// OID -> row lookup. The key is a 20-byte value, not a 40-character SHA
    /// string, which keeps navigation away from per-query string allocation.
    /// </summary>
    // This index is intentionally part of the store rather than the graph
    // projection: navigation and star-map double-click both need to go from a
    // repository object id back to the visible row. Using ContentAddress keys
    // avoids allocating a 40-character hex string for every lookup.
    public bool TryGetRow(ContentAddress oid, out int row) =>
        this.rowByOid.TryGetValue(oid, out row);
}
