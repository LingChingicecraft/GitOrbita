using System;
using System.Collections.Generic;
using GitOrbita.Repository;
using GitOrbita.Repository.Session;

namespace GitOrbita.Desktop.History;

// Refs are small in number but easy to get wrong because they are attached to
// rows, not to the commit objects themselves. The snapshot is the source of
// truth: HEAD, local branches, remote-tracking branches and tags are converted
// to typed entries and attached to the row whose OID matches the ref target.
//
// Two constraints from the storage contract shape this file:
//
// - Refs are sparse. A row stores no ref array; the store's ref table is a
//   dictionary from row index to a small typed array. Most rows never appear.
// - Ref identity is (Kind, Name), not a presentation string. This keeps
//   "tag: v1" from colliding with a branch literally named "tag: v1", and it
//   lets the UI own the "HEAD -> main" / "tag: v1" spelling.
//
// R-14 is the storage counterpart of a known repository-rotation bug: duplicate
// ref entries from multiple enumeration paths must not crash a dictionary
// build. The seen set below removes duplicates before a list is created.
// Presentation remains deterministic: HEAD first, then local refs, remotes,
// and tags, each in snapshot order.

/// <summary>
/// Builds the typed ref set attached to commit rows and owns the UI spelling
/// for those refs. The store keeps identity (Kind, Name); formatting stays here.
/// </summary>
internal static class CommitRefs
{
    // The snapshot itself is immutable for this load. No live ref updates are
    // folded into an existing store; a ref change invalidates the store and
    // starts a new load. That is why this method can return plain arrays and
    // why the store can treat them as immutable after construction.
    //
    // Address parsing is intentionally tolerant: a ref entry whose address is
    // not a commit OID cannot be attached to a row, but it is not a reason to
    // crash the whole UI. The parent-edge states surface missing objects; refs
    // are merely labels attached to rows that do exist.
    /// <summary>
    /// Builds a sparse OID -> ref list from the current repository snapshot.
    /// Duplicate ref identities are collapsed instead of throwing: this is the
    /// storage counterpart of the duplicate-ref risk described by R-14.
    /// </summary>
    public static Dictionary<ContentAddress, CommitRefEntry[]> Build(RepoSnapshot snapshot)
    {
        var result = new Dictionary<ContentAddress, List<CommitRefEntry>>();
        var seen = new HashSet<(ContentAddress Oid, CommitRefKind Kind, string Name)>();

        // A local helper keeps every branch of the snapshot (HEAD, local,
        // remote, tag) on one deduplication path.
        void Add(string? address, CommitRefKind kind, string? name)
        {
            if (string.IsNullOrWhiteSpace(address) || string.IsNullOrWhiteSpace(name))
            {
                return;
            }

            if (!ContentAddress.TryParse(address, out var oid))
            {
                // An unknown address cannot be attached to a row. Do not throw
                // during UI projection; the loader will surface missing objects
                // through the parent-edge states instead.
                return;
            }

            if (!seen.Add((oid, kind, name)))
            {
                return;
            }

            if (!result.TryGetValue(oid, out var entries))
            {
                entries = new List<CommitRefEntry>();
                result[oid] = entries;
            }

            entries.Add(new CommitRefEntry(kind, name));
        }

        // Keep the current label semantics: HEAD is only shown when the
        // snapshot knows both the address and the branch name.
        //
        // A detached HEAD has no branch name, so the old graph did not attach a
        // HEAD label. Preserve that behavior here rather than inventing a
        // "HEAD -> HEAD" label that would have no branch target to display.
        if (!string.IsNullOrWhiteSpace(snapshot.HeadAddress) &&
            !string.IsNullOrWhiteSpace(snapshot.HeadBranch))
        {
            Add(snapshot.HeadAddress, CommitRefKind.Head, snapshot.HeadBranch);
        }

        foreach (var branch in snapshot.LocalBranches)
        {
            // The HEAD row already renders "HEAD -> branch"; avoid repeating
            // the same branch name as a second label on that row. The check is
            // ordinal because ref names are case-sensitive Git identities;
            // the UI's path comparison rules are deliberately not reused here.
            if (string.Equals(branch.Name, snapshot.HeadBranch, StringComparison.Ordinal))
            {
                continue;
            }

            Add(branch.Address, CommitRefKind.LocalBranch, branch.Name);
        }

        foreach (var branch in snapshot.RemoteBranches)
        {
            // origin/HEAD is a symbolic alias, not an additional ref worth
            // showing on a row; the current graph skips it as well.
            if (branch.Name.EndsWith("/HEAD", StringComparison.Ordinal))
            {
                continue;
            }

            Add(branch.Address, CommitRefKind.RemoteBranch, branch.Name);
        }

        foreach (var tag in snapshot.Tags)
        {
            // Tag targets are used as-is. The old graph also attached the tag's
            // snapshot address to whichever row matched; annotated tag object
            // peeling remains a repository-layer concern, not a ref-label one.
            Add(tag.Address, CommitRefKind.Tag, tag.Name);
        }

        // Materialize lists into arrays once. The store receives immutable
        // arrays, so a reader cannot append to a row's ref list through the
        // IReadOnlyList returned by CommitStore.Refs.
        var arrays = new Dictionary<ContentAddress, CommitRefEntry[]>(result.Count);
        foreach (var pair in result)
        {
            arrays[pair.Key] = pair.Value.ToArray();
        }

        return arrays;
    }

    /// <summary>Formats one typed ref for the existing graph/detail UI.</summary>
    // The kind is the discriminator, so a branch literally named "tag: v1"
    // stays a local branch and a tag named "v1" stays a tag. Do not flatten
    // this into a single string during storage; that would lose the identity
    // needed for deduplication and future UI changes.
    public static string Format(CommitRefEntry entry) => entry.Kind switch
    {
        CommitRefKind.Head => "HEAD → " + entry.Name,
        CommitRefKind.LocalBranch => entry.Name,
        CommitRefKind.RemoteBranch => "remotes/" + entry.Name,
        CommitRefKind.Tag => "tag: " + entry.Name,
        _ => entry.Name,
    };
}
