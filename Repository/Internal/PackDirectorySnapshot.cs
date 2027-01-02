using GitOrbita.Repository.IO;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace GitOrbita.Repository.Internal;

// D36 pack index and loose directory snapshot.
//
// The v0 object reader repeated two filesystem operations for every commit:
// it listed the pack directory to find every *.idx file, and it checked the
// loose object path before falling back to a pack. On a 100k packed repository
// that is one directory enumeration and two existence checks per commit. The
// measured cost was dominated by those repeated directory operations, not by
// zlib decompression or index lookup.
//
// This class records what the object directories looked like at one instant:
// the parsed pack indexes and the two-hex loose fanout directories that
// existed. A lookup then uses only memory. The snapshot is immutable after
// construction; refresh replaces the whole instance instead of mutating it in
// place, so an in-flight reader always observes one consistent directory view
// (C1).
//
// The snapshot is a cache, not an authority. The caller must refresh it once
// when a lookup misses or when a pack named by the snapshot cannot be opened.
// That refresh is what keeps a long-lived session from treating "not in the
// old snapshot" as "not in the repository" (R-17) and from silently returning
// a partial answer after an external repack (R-9). In-place replacement of a
// pack with the same basename is still bounded by the caller's refresh point;
// the mtime/size invalidation required by C1 belongs to the later metadata
// API, not to this experiment.
//
// Design boundaries for this first experiment:
//
// 1. The snapshot is built only from directory listings and *.idx contents.
//    It does not read *.pack headers, *.rev files, multi-pack-index, or
//    commit-graph. Those formats could remove more per-object work, but each
//    one changes the evidence used for existence and must be designed
//    separately.
// 2. The loose directory set is a positive hint. A missing fanout directory
//    skips a per-object check; a present directory still checks the exact
//    object path, because a directory can contain many objects and only one
//    of them is the requested address.
// 3. Pack-file existence is captured once per snapshot. The .pack file is
//    not opened while scanning; opening happens on the first object hit. A
//    disappearance between those two events is handled by the caller's
//    single refresh, not by a hidden retry loop inside this class.
// 4. Index parse failures are not converted into an empty snapshot. A broken
//    index is a structural failure and must surface as an exception (R-9);
//    treating it as "object absent" would make a corrupt repository look
//    like a shallow one.
internal sealed class PackDirectorySnapshot
{
    // One parsed *.idx file plus the pack path it names. PackFileExists is
    // captured while the directory is scanned so a normal lookup does not have
    // to ask the filesystem about the .pack file for every object. A false
    // value is not treated as "object missing": the caller refreshes once and
    // then reports the structural error if the index still points at no pack.
    internal sealed class PackEntry
    {
        // Pack path derived from the index basename, e.g. pack-abc.pack.
        public readonly string PackedFilePath;

        // Whether that .pack file existed when this snapshot was built. This is
        // a directory-level fact, not a per-object check.
        public readonly bool PackFileExists;

        // Parsed OID -> (offset, crc) table for this one pack. The dictionary is
        // read-only after construction; IndexReader creates a fresh dictionary
        // for each scan, so a refresh never shares mutable index state with an
        // older snapshot.
        public readonly Dictionary<ContentAddress, PackIndexEntry> Entries;

        public PackEntry(
            string packedFilePath,
            bool packFileExists,
            Dictionary<ContentAddress, PackIndexEntry> entries)
        {
            this.PackedFilePath = packedFilePath;
            this.PackFileExists = packFileExists;
            this.Entries = entries;
        }
    }

    // Packs are kept in directory enumeration order. A lookup walks this array
    // in that order and returns the first index that contains the address,
    // matching the old "first matching index entry" behavior when the same
    // object is present in more than one pack.
    private readonly PackEntry[] packs;

    // Only two-hex directory names are stored. objects/pack and objects/info are
    // intentionally absent: they are not loose fanout directories. Keeping this
    // set makes a packed-only repository skip every loose existence check,
    // which is the second large filesystem cost measured by the D35 probe.
    private readonly HashSet<string> looseDirectories;

    private PackDirectorySnapshot(
        PackEntry[] packs,
        HashSet<string> looseDirectories)
    {
        this.packs = packs;
        this.looseDirectories = looseDirectories;
    }

    // Reads the current object directory shape once. The caller holds the
    // ContentReader refresh lock so two readers do not parse every index twice
    // at the same time. IndexReader can still fail on a corrupt index; that
    // exception is intentionally allowed to propagate rather than being turned
    // into an empty snapshot, because a corrupt index is not "no objects"
    // (R-9).
    public static async Task<PackDirectorySnapshot> ReadAsync(
        IFileSystem fileSystem,
        BufferPool pool,
        string contentBasePath,
        string packedBasePath,
        CancellationToken ct)
    {
        // Git can use any matching pack/index basename, not only the default
        // pack-* prefix. GetFilesAsync preserves that contract by asking for
        // every *.idx under the pack directory.
        var indexFiles = await fileSystem.GetFilesAsync(
            packedBasePath, "*.idx", ct);

        var packs = new List<PackEntry>(indexFiles.Length);
        foreach (var indexFilePath in indexFiles)
        {
            // The index basename is the pack basename. Keeping the relative
            // directory part makes nested pack layouts work the same way as the
            // previous ContentReader code did.
            var relativePath = indexFilePath.Substring(
                packedBasePath.Length + 1);
            var baseName = fileSystem.Combine(
                fileSystem.GetDirectoryPath(relativePath),
                Path.GetFileNameWithoutExtension(relativePath));
            var packedFilePath = fileSystem.Combine(
                packedBasePath,
                baseName + ".pack");

            // Parse the index before checking the pack. The old path also
            // parsed all indexes first; keeping that order preserves the error
            // behavior for a corrupt index that sits next to a missing pack.
            var entries = await IndexReader.ReadIndexAsync(
                indexFilePath,
                fileSystem,
                pool,
                ct);

            // This is the one pack-level existence check per snapshot instead
            // of one per object lookup. If the pack disappears after the scan,
            // the caller catches FileNotFoundException and refreshes once.
            var packFileExists = await fileSystem.IsFileExistsAsync(
                packedFilePath, ct);

            packs.Add(new PackEntry(
                packedFilePath,
                packFileExists,
                entries));
        }

        // Enumerate only the top-level object directory. Loose objects live in
        // objects/<first-byte-hex>/<remaining-38-hex>; any other entry (pack,
        // info, a file, a non-hex directory) cannot be a loose fanout directory
        // and must not make the lookup believe a loose object might exist.
        var looseDirectories = new HashSet<string>(StringComparer.Ordinal);
        var objectEntries = await fileSystem.GetDirectoryEntriesAsync(
            contentBasePath, ct);
        foreach (var entry in objectEntries)
        {
            var name = fileSystem.GetFileName(entry);
            if (IsFanoutDirectoryName(name))
            {
                // Git uses lowercase names. Normalize defensively so a lookup
                // can compare one canonical form.
                looseDirectories.Add(name.ToLowerInvariant());
            }
        }

        return new PackDirectorySnapshot(
            packs.ToArray(),
            looseDirectories);
    }

    // A loose fanout directory name is exactly two hexadecimal characters.
    // This deliberately accepts both cases; the caller normalizes before
    // lookup. Non-hex entries are ignored because no object address can ever
    // map into them.
    private static bool IsFanoutDirectoryName(string name)
    {
        if (name.Length != 2)
        {
            return false;
        }

        return IsHexDigit(name[0]) && IsHexDigit(name[1]);
    }

    private static bool IsHexDigit(char ch) =>
        (ch >= '0' && ch <= '9') ||
        (ch >= 'a' && ch <= 'f') ||
        (ch >= 'A' && ch <= 'F');

    // The loose check is a positive test only. A missing fanout directory means
    // "do not ask the filesystem about a loose file"; a present one still needs
    // the exact path existence check because a directory can contain objects
    // other than the requested address.
    public bool HasLooseDirectory(string fanout) =>
        this.looseDirectories.Contains(fanout);

    // Finds the first pack index that contains the requested address. The
    // returned PackEntry may still have PackFileExists == false; the caller
    // owns the refresh/error decision because only it knows whether this is the
    // first attempt or the post-refresh retry (R-17/R-9).
    public bool TryFind(
        ContentAddress address,
        out PackEntry pack,
        out PackIndexEntry packEntry)
    {
        foreach (var candidate in this.packs)
        {
            if (candidate.Entries.TryGetValue(address, out packEntry))
            {
                pack = candidate;
                return true;
            }
        }

        pack = null!;
        packEntry = default;
        return false;
    }
}
