////////////////////////////////////////////////////////////////////////////
//
// GitReader - Lightweight Git local repository traversal library.
// Copyright (c) Kouji Matsui (@kozy_kekyo, @kekyo@mi.kekyo.net)
//
// Licensed under Apache-v2: https://opensource.org/licenses/Apache-2.0
//
////////////////////////////////////////////////////////////////////////////

using GitOrbita.Repository.IO;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace GitOrbita.Repository.Internal;

internal sealed class ContentReader : IDisposable
{
    private const int preloadBufferSize = 65536;
    private static readonly int maxStreamCache = 16;

    private sealed class StreamCacheHolder
    {
        public readonly string Path;
        public readonly ulong Offset;
        public readonly ContentKind Type;
        public readonly WrappedStream Stream;
        public DateTime Limit;
#if DEBUG
        public int HitCount;
#endif
        public StreamCacheHolder(
            string path, ulong offset, ContentKind type,
            WrappedStream stream, DateTime limit)
        {
            this.Path = path;
            this.Offset = offset;
            this.Type = type;
            this.Stream = stream;
            this.Limit = limit;
        }
    }

    private readonly BufferPool pool;
    private readonly IConcurrentScope concurrentScope;
    private readonly IFileSystem fileSystem;
    private readonly FileStreamCache fileStreamCache;
    private readonly string contentBasePath;
    private readonly string packedBasePath;
    private readonly AsyncLock locker = new();
    // D36 pack directory snapshot. This field holds the parsed indexes and
    // loose fanout directories that were visible at the last directory scan.
    // It is replaced as a whole, never mutated in place, so a reader that
    // already holds an old snapshot can keep using it while another reader
    // refreshes the directory (C1). The snapshot is only a cache: a miss or a
    // missing pack file must refresh it before the caller is allowed to
    // conclude that an object is absent (R-17).
    private PackDirectorySnapshot? packSnapshot;
    private readonly LinkedList<StreamCacheHolder> streamLRUCache = new();
    private readonly Timer streamLRUCacheExhaustTimer;
#if DEBUG
    internal int hitCount;
    internal int missCount;
#endif

    public ContentReader(
        BufferPool pool,
        IConcurrentScope concurrentScope,
        IFileSystem fileSystem,
        FileStreamCache fileStreamCache,
        string gitPath)
    {
        this.pool = pool;
        this.concurrentScope = concurrentScope;
        this.fileSystem = fileSystem;
        this.fileStreamCache = fileStreamCache;
        this.contentBasePath = fileSystem.Combine(
            gitPath,
            "objects");
        this.packedBasePath = fileSystem.Combine(
            this.contentBasePath,
            "pack");
        this.streamLRUCacheExhaustTimer =
            new(this.ExhaustStreamCache, null,
                Utilities.Infinite, Utilities.Infinite);
    }

    public void Dispose()
    {
        using var _ = this.locker.Lock();

        this.packSnapshot = null;

        lock (this.streamLRUCache)
        {
            this.streamLRUCacheExhaustTimer.Change(
                Utilities.Infinite, Utilities.Infinite);
            this.streamLRUCacheExhaustTimer.Dispose();

            while (this.streamLRUCache.First is { } holder)
            {
                holder.Value.Stream.Dispose();
                this.streamLRUCache.Remove(holder);
#if DEBUG
                if (holder.Value.HitCount >= 1)
                {
                    this.hitCount += holder.Value.HitCount;
                }
                else
                {
                    this.missCount++;
                }
#endif
            }
        }
    }

    //////////////////////////////////////////////////////////////////////////

    private async ValueTask<ContentStream?> OpenLooseContentAsync(
        string contentPath, ContentAddress ContentAddress, CancellationToken ct)
    {
        void Throw(int step) =>
            throw new InvalidDataException(
                $"Could not parse the object. ContentAddress={ContentAddress}, Step={step}");

        var fs = await this.fileStreamCache.OpenAsync(contentPath, ct);

        try
        {
            var zlibStream = await ZLibStream.CreateAsync(fs, this.pool, ct);

            using var preloadBuffer = this.pool.Take(preloadBufferSize);
            var read = await zlibStream.ReadAsync(
                preloadBuffer, 0, preloadBuffer.Length, ct);

            var preloadIndex = 0;
            while (true)
            {
                if (preloadIndex >= read)
                {
                    Throw(1);
                }

                if (preloadBuffer[preloadIndex] == 0x00)
                {
                    break;
                }

                preloadIndex++;
            }

            var headerElements = Utilities.UTF8.GetString(preloadBuffer, 0, preloadIndex).
                Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (headerElements.Length != 2)
            {
                Throw(2);
            }

            var typeString = headerElements[0];
            if (!Utilities.TryParse<ContentKind>(typeString, true, out var type))
            {
                Throw(3);
            }

            if (!ulong.TryParse(
                headerElements[1],
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out var length))
            {
                Throw(4);
            }
            if (length > long.MaxValue)
            {
                // Couldn't seek over ceil of int64 on .NET
                Throw(5);
            }

            preloadIndex++;

            var stream = new RangedStream(
                new ConcatStream(
                    new PreloadedStream(preloadBuffer.Detach(), preloadIndex, read),
                    zlibStream),
                (long)length);

            return new(stream, type);
        }
        catch
        {
            fs.Dispose();
            throw;
        }
    }

    //////////////////////////////////////////////////////////////////////////

    // Returns the current pack directory snapshot. On the first call, and after
    // a caller-detected miss, this scans the directory and parses every *.idx.
    // The whole snapshot is replaced while holding the existing reader lock, so
    // concurrent readers either observe the old complete snapshot or the new
    // complete snapshot, never a half-updated index list (C1).
    private async Task<PackDirectorySnapshot> GetOrRefreshPackSnapshotAsync(
        bool refresh, CancellationToken ct)
    {
        // The fast path does not take the lock: an immutable snapshot reference
        // is safe to read concurrently. This is the common case during a commit
        // walk, where thousands of lookups must not serialize on a lock.
        if (!refresh && this.packSnapshot is { } cached)
        {
            return cached;
        }

        using var _ = await this.locker.LockAsync(ct);

        // Double-check after acquiring the lock. Another reader may have
        // refreshed while this one was waiting; reusing that snapshot avoids a
        // second directory scan. The refresh flag still forces one rescan even
        // if another reader refreshed earlier, because the caller is retrying
        // after a miss and needs a view newer than its own failed attempt.
        if (!refresh && this.packSnapshot is { } raced)
        {
            return raced;
        }

        var snapshot = await PackDirectorySnapshot.ReadAsync(
            this.fileSystem,
            this.pool,
            this.contentBasePath,
            this.packedBasePath,
            ct);

        this.packSnapshot = snapshot;
        return snapshot;
    }

    //////////////////////////////////////////////////////////////////////////

    // https://git-scm.com/docs/pack-format

    public static bool TryGetVariableSize(
        byte[] buffer, int bufferCount, ref int index, out ulong value, int initialBits)
    {
        if (index >= bufferCount)
        {
            value = 0;
            return false;
        }

        var hb = buffer[index++];
        var mask = (byte)(~(0xff << initialBits));
        value = (uint)(hb & mask);

        var shift = initialBits;

        while ((hb & 0x80) != 0)
        {
            if (index >= bufferCount)
            {
                return false;
            }
            if (shift >= 64)
            {
                return false;
            }

            hb = buffer[index++];
            value |= ((ulong)(uint)(hb & 0x7f)) << shift;
            shift += 7;
        }

        return true;
    }

    public static bool TryGetVariableOffset(
        byte[] buffer, int bufferCount, ref int index, out ulong value)
    {
        value = ulong.MaxValue;
        var bits = 0;
        byte hb;
        do
        {
            value++;

            if (index >= bufferCount)
            {
                return false;
            }
            if (bits >= 64)
            {
                return false;
            }

            hb = buffer[index++];
            value = (value << 7) | (uint)(hb & 0x7f);
            bits += 7;
        }
        while ((hb & 0x80) != 0);

        return true;
    }

    private enum RawContentKind : byte
    {
        Invalid1 = 0x00,
        Commit = 0x01,         // OBJ_COMMIT
        Tree = 0x02,           // OBJ_TREE
        Blob = 0x03,           // OBJ_BLOB
        Tag = 0x04,            // OBJ_TAG
        Invalid2 = 0x05,
        OffsetDelta = 0x06,    // OBJ_OFS_DELTA
        ReferenceDelta = 0x07, // OBJ_REF_DELTA
    }

    private void ExhaustStreamCache(object? _)
    {
        var now = DateTime.Now;

        lock (this.streamLRUCache)
        {
            var holder = this.streamLRUCache.First;
            while (holder != null)
            {
                if (holder.Value.Limit <= now)
                {
                    holder.Value.Stream.Dispose();  // [1]
                    this.streamLRUCache.Remove(holder);
                }

                holder = holder.Next;
            }

            if (this.streamLRUCache.Count >= 1)
            {
                var dueTime = this.streamLRUCache.First!.Value.Limit - now;
                if (dueTime < TimeSpan.Zero)
                {
                    dueTime = TimeSpan.Zero;
                }

                this.streamLRUCacheExhaustTimer.Change(
                    dueTime, Utilities.Infinite);
            }
            else
            {
                this.streamLRUCacheExhaustTimer.Change(
                    Utilities.Infinite, Utilities.Infinite);
            }
        }
    }

    private Stream AddToCache(
        string packedFilePath, ulong offset, ContentKind type,
        Stream stream, bool disableCaching)
    {
        if (disableCaching || maxStreamCache <= 1)
        {
            return stream;
        }

        var heldStream = new WrappedStream(stream);
        var cachedStream = heldStream.Clone();   // [1]

        var now = DateTime.Now;
        var limit = now.Add(TimeSpan.FromSeconds(10));

        lock (this.streamLRUCache)
        {
            this.streamLRUCache.AddFirst(
                new StreamCacheHolder(packedFilePath, offset, type, heldStream, limit));

            while (this.streamLRUCache.Count > maxStreamCache)
            {
                var holder = this.streamLRUCache.Last!;
                holder.Value.Stream.Dispose();
                this.streamLRUCache.Remove(holder);
#if DEBUG
                if (holder.Value.HitCount >= 1)
                {
                    this.hitCount += holder.Value.HitCount;
                }
                else
                {
                    this.missCount++;
                }
#endif
            }

            if (this.streamLRUCache.Count >= 1)
            {
                var dueTime = this.streamLRUCache.First!.Value.Limit - now;
                if (dueTime < TimeSpan.Zero)
                {
                    dueTime = TimeSpan.Zero;
                }

                // Race condition [1]:
                // If dueTime is zero here, ExhaustStreamCache is called directly in same thread context.
                // Within ExhaustStreamCache, the heldStream will be released,
                // when it returns here, the counter of the stream may be 0.
                // Therefore, cachedStreams for return are cloned in advance so that the counter does not become 0.
                this.streamLRUCacheExhaustTimer.Change(
                    dueTime, Utilities.Infinite);
            }
        }

        return cachedStream;
    }

    private async ValueTask<ContentStream> OpenFromPackedFileAsync(
        string packedFilePath, ulong offset, bool disableCaching, CancellationToken ct)
    {
        if (maxStreamCache >= 2)
        {
            var dueTime = TimeSpan.FromSeconds(10);
            var limit = DateTime.Now.Add(dueTime);

            lock (this.streamLRUCache)
            {
                var holder = this.streamLRUCache.First;
                while (holder != null)
                {
                    if (holder.Value.Path == packedFilePath &&
                        holder.Value.Offset == offset)
                    {
                        this.streamLRUCache.Remove(holder);
                        this.streamLRUCache.AddFirst(holder);

                        holder.Value.Limit = limit;
#if DEBUG
                        Interlocked.Increment(ref holder.Value.HitCount);
#endif
                        this.streamLRUCacheExhaustTimer.Change(
                            dueTime, Utilities.Infinite);

                        return new(holder.Value.Stream.Clone(), holder.Value.Type);
                    }

                    holder = holder.Next;
                }
            }
        }

        void Throw(int step) =>
            throw new InvalidDataException(
                $"Could not parse the object. File={packedFilePath}, Offset={offset}, Step={step}");

        var fs = await this.fileStreamCache.OpenAsync(packedFilePath, ct);

        try
        {
            fs.Seek((long)offset, SeekOrigin.Begin);

            using var preloadBuffer = this.pool.Take(preloadBufferSize);
            var read = await fs.ReadAsync(preloadBuffer, 0, preloadBuffer.Length, ct);
            if (read == 0)
            {
                Throw(1);
            }

            var type = (RawContentKind)((preloadBuffer[0] & 0x70) >> 4);

            var preloadIndex = 0;
            if (!TryGetVariableSize(
                preloadBuffer, read, ref preloadIndex, out var contentSize, 4))
            {
                Throw(2);
            }
            if (contentSize > long.MaxValue)
            {
                // Couldn't seek over ceil of int64 on .NET
                Throw(3);
            }

            switch (type)
            {
                case RawContentKind.OffsetDelta:
                    {
                        if (!TryGetVariableOffset(
                            preloadBuffer, read, ref preloadIndex, out var referenceRelativeOffset))
                        {
                            Throw(4);
                        }
                        var referenceOffset = offset - referenceRelativeOffset;
                        if (referenceOffset > long.MaxValue)
                        {
                            // Couldn't seek over ceil of int64 on .NET
                            Throw(5);
                        }

                        var stream = new ConcatStream(
                            new PreloadedStream(preloadBuffer.Detach(), preloadIndex, read),
                            fs);

                        var (zlibStream, packEntry) = await this.concurrentScope.Join(
                            ZLibStream.CreateAsync(stream, this.pool, ct),
                            this.OpenFromPackedFileAsync(packedFilePath, referenceOffset, disableCaching, ct));

                        try
                        {
                            var deltaDecodedStream = await DeltaDecodedStream.CreateAsync(
                                packEntry.Stream,
                                new RangedStream(zlibStream, (long)contentSize),
                                this.pool,
                                this.fileSystem,
                                ct);

                            var wrappedStream = this.AddToCache(
                                packedFilePath, offset, packEntry.Type,
                                await MemoizedStream.CreateAsync(deltaDecodedStream, -1, this.pool, this.fileSystem, ct),
                                disableCaching);

                            return new(wrappedStream, packEntry.Type);
                        }
                        catch
                        {
                            zlibStream.Dispose();
                            packEntry.Stream.Dispose();
                            throw;
                        }
                    }

                case RawContentKind.ReferenceDelta:
                    {
                        if ((preloadIndex + 20) >= read)
                        {
                            Throw(6);
                        }

                        using var hashCode = this.pool.Take(20);
                        Array.Copy(preloadBuffer, preloadIndex, hashCode, 0, hashCode.Length);
                        preloadIndex += hashCode.Length;
                        var referenceHash = new ContentAddress(hashCode);

                        var stream = new ConcatStream(
                            new PreloadedStream(preloadBuffer.Detach(), preloadIndex, read),
                            fs);

                        var (zlibStream, packEntry) = await this.concurrentScope.Join(
                            ZLibStream.CreateAsync(stream, this.pool, ct),
                            this.OpenAsync(referenceHash, disableCaching, ct));

                        try
                        {
                            if (packEntry is not { } oe)
                            {
                                throw new InvalidDataException();
                            }

                            var deltaDecodedStream = await DeltaDecodedStream.CreateAsync(
                                oe.Stream,
                                new RangedStream(zlibStream, (long)contentSize),
                                this.pool,
                                this.fileSystem,
                                ct);

                            var wrappedStream = this.AddToCache(
                                packedFilePath, offset, oe.Type,
                                await MemoizedStream.CreateAsync(deltaDecodedStream, -1, this.pool, this.fileSystem, ct),
                                disableCaching);

                            return new(wrappedStream, oe.Type);
                        }
                        catch
                        {
                            zlibStream.Dispose();
                            packEntry?.Stream.Dispose();
                            throw;
                        }
                    }

                case RawContentKind.Commit:
                case RawContentKind.Tree:
                case RawContentKind.Blob:
                case RawContentKind.Tag:
                    {
                        var stream = new ConcatStream(
                            new PreloadedStream(preloadBuffer.Detach(), preloadIndex, read),
                            fs);

                        var zlibStream = await ZLibStream.CreateAsync(stream, this.pool, ct);
                        var contentKind = (ContentKind)(int)type;

                        var wrappedStream = this.AddToCache(
                            packedFilePath, offset, contentKind,
                            await MemoizedStream.CreateAsync(zlibStream, (long)contentSize, this.pool, this.fileSystem, ct),
                            disableCaching);

                        return new(wrappedStream, contentKind);
                    }

                default:
                    Throw(7);
                    throw new NotImplementedException();
            }
        }
        catch
        {
            fs.Dispose();
            throw;
        }
    }

    // Opens one object using the directory snapshot. A null return means "not
    // found in this snapshot"; OpenAsync then refreshes the snapshot once and
    // retries. A missing pack file is also a null return on the first pass, but
    // on the retry pass it becomes the same structural error the old reader
    // raised when an index pointed at no pack (R-9/R-17). Other I/O errors are
    // not swallowed: they propagate unchanged.
    private async ValueTask<ContentStream?> TryOpenFromSnapshotAsync(
        ContentAddress ContentAddress,
        bool disableCaching,
        PackDirectorySnapshot snapshot,
        bool isRetry,
        CancellationToken ct)
    {
        var contentPath = this.fileSystem.Combine(
            this.contentBasePath,
            BitConverter.ToString(ContentAddress.HashCode, 0, 1).ToLowerInvariant(),
            BitConverter.ToString(ContentAddress.HashCode, 1).Replace("-", string.Empty).ToLowerInvariant());

        // The snapshot lists which two-hex fanout directories exist. An absent
        // directory means no loose object can live there, so the per-object
        // existence check is skipped. A present directory still checks the
        // exact file below; it may contain other addresses.
        var fanout = BitConverter.ToString(
            ContentAddress.HashCode, 0, 1).ToLowerInvariant();
        if (snapshot.HasLooseDirectory(fanout) &&
            await this.fileSystem.IsFileExistsAsync(contentPath, ct))
        {
            // Loose objects keep precedence over packed ones, as before. The
            // snapshot only removes the existence check when the whole fanout
            // directory was absent; a present directory still checks the exact
            // file because it can contain other addresses.
            return await this.OpenLooseContentAsync(contentPath, ContentAddress, ct);
        }

        if (!snapshot.TryFind(
            ContentAddress, out var pack, out var packEntry))
        {
            // Not in any index of this snapshot. On the first pass the caller
            // refreshes the directory; on the retry pass the object is absent.
            return null;
        }

        if (packEntry.Offset > long.MaxValue)
        {
            throw new InvalidDataException(
                $"Could not parse the object. ContentAddress={ContentAddress}, File={pack.PackedFilePath}, Step=1");
        }

        if (!pack.PackFileExists)
        {
            if (isRetry)
            {
                // The refreshed snapshot still names this pack, but the pack
                // file does not exist. That is a structural inconsistency, not
                // a missing object, so it must not be reported as a clean miss.
                throw new InvalidDataException(
                    $"Could not parse the object. ContentAddress={ContentAddress}, File={pack.PackedFilePath}, Step=2");
            }
            return null;
        }

        try
        {
            return await this.OpenFromPackedFileAsync(
                pack.PackedFilePath, packEntry.Offset, disableCaching, ct);
        }
        catch (FileNotFoundException)
        {
            // The pack existed during the scan but disappeared before it could
            // be opened (an external gc/repack). Refresh once before deciding
            // the object is gone; never return stale "not found" (C1/R-17).
            if (isRetry)
            {
                throw new InvalidDataException(
                    $"Could not parse the object. ContentAddress={ContentAddress}, File={pack.PackedFilePath}, Step=2");
            }
            return null;
        }
    }

    //////////////////////////////////////////////////////////////////////////

    public async ValueTask<ContentStream?> OpenAsync(
        ContentAddress ContentAddress, bool disableCaching, CancellationToken ct)
    {
        // Fast path: use the immutable directory snapshot for both the loose
        // fanout check and the pack index lookup. No directory enumeration or
        // pack-file existence check happens here on a hit.
        var snapshot = await this.GetOrRefreshPackSnapshotAsync(
            refresh: false, ct);

        if (await this.TryOpenFromSnapshotAsync(
            ContentAddress, disableCaching, snapshot, false, ct) is { } stream)
        {
            return stream;
        }

        // One refresh per miss. This bounds the extra directory scans for a
        // genuinely absent object to one and is the only place a long-lived
        // reader is allowed to notice an external repack (C1). The refreshed
        // view is then retried for both loose and packed objects.
        var refreshed = await this.GetOrRefreshPackSnapshotAsync(
            refresh: true, ct);

        return await this.TryOpenFromSnapshotAsync(
            ContentAddress, disableCaching, refreshed, true, ct);
    }
}
