using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GitOrbita.Repository.Primitive;

namespace GitOrbita.Repository.Internal;

// D36 experiment tests. These tests pin the two behaviors the directory
// snapshot is allowed to optimize: a packed commit lookup must keep working
// without scanning the pack directory on every read, and an object added after
// the snapshot was taken must still be found after the single refresh that a
// miss performs.
//
// The tests use a wrapper around StandardFileSystem rather than a fake
// repository so they exercise the real ContentReader and real pack parser. A
// fake filesystem would let the test pass even if ContentReader stopped using
// the snapshot, which is exactly the regression these tests must catch.
public sealed class PackDirectorySnapshotTests
{
    // Counts directory scans and loose-object existence checks. The snapshot is
    // supposed to remove these from the hot path, so the assertions below are
    // call-count assertions, not timing assertions. Timing would be flaky on
    // CI and would not explain which filesystem operation was avoided.
    private sealed class CountingFileSystem : IO.IFileSystem
    {
        private readonly IO.IFileSystem inner;
        private readonly object gate = new();
        private int idxScans;
        private int packExistenceChecks;
        private int looseExistenceChecks;

        public CountingFileSystem(IO.IFileSystem inner) =>
            this.inner = inner;

        public int IdxScans
        {
            get
            {
                lock (this.gate)
                {
                    return this.idxScans;
                }
            }
        }

        public int PackExistenceChecks
        {
            get
            {
                lock (this.gate)
                {
                    return this.packExistenceChecks;
                }
            }
        }

        public int LooseExistenceChecks
        {
            get
            {
                lock (this.gate)
                {
                    return this.looseExistenceChecks;
                }
            }
        }

        public string Combine(params string[] paths) =>
            this.inner.Combine(paths);

        public string GetDirectoryPath(string path) =>
            this.inner.GetDirectoryPath(path);

        public string GetFullPath(string path) =>
            this.inner.GetFullPath(path);

        public bool IsPathRooted(string path) =>
            this.inner.IsPathRooted(path);

        public string ResolveRelativePath(string basePath, string path) =>
            this.inner.ResolveRelativePath(basePath, path);

        public string GetFileName(string path) =>
            this.inner.GetFileName(path);

        public string GetRelativePath(string basePath, string path) =>
            this.inner.GetRelativePath(basePath, path);

        public string ToPosixPath(string path) =>
            this.inner.ToPosixPath(path);

        public async Task<bool> IsFileExistsAsync(
            string path, CancellationToken ct)
        {
            lock (this.gate)
            {
                if (path.EndsWith(".pack", StringComparison.Ordinal))
                {
                    this.packExistenceChecks++;
                }
                else if (path.EndsWith(".pack", StringComparison.Ordinal) == false &&
                         path.IndexOf("objects", StringComparison.Ordinal) >= 0)
                {
                    this.looseExistenceChecks++;
                }
            }

            return await this.inner.IsFileExistsAsync(path, ct);
        }

        public async Task<string[]> GetFilesAsync(
            string basePath, string match, CancellationToken ct)
        {
            if (match == "*.idx")
            {
                lock (this.gate)
                {
                    this.idxScans++;
                }
            }

            return await this.inner.GetFilesAsync(basePath, match, ct);
        }

        public Task<Stream> OpenAsync(
            string path, bool isSeekable, CancellationToken ct) =>
            this.inner.OpenAsync(path, isSeekable, ct);

        public Task<IO.TemporaryFileDescriptor> CreateTemporaryAsync(
            CancellationToken ct) =>
            this.inner.CreateTemporaryAsync(ct);

        public Task<bool> IsDirectoryExistsAsync(
            string path, CancellationToken ct) =>
            this.inner.IsDirectoryExistsAsync(path, ct);

        public Task<string[]> GetDirectoryEntriesAsync(
            string path, CancellationToken ct) =>
            this.inner.GetDirectoryEntriesAsync(path, ct);
    }

    // Builds a small repository with packed objects, no loose objects, and a
    // linear commit history. The commits are produced by real git so the pack
    // and index formats are exactly what a user repository contains.
    private static async Task<string> CreatePackedRepositoryAsync()
    {
        var path = Path.GetFullPath(
            Path.Combine(
                Path.GetTempPath(),
                $"GitOrbita_PackSnapshot_{Guid.NewGuid():N}"));
        Directory.CreateDirectory(path);

        await TestUtilities.RunGitCommandAsync(path, "init");
        await TestUtilities.RunGitCommandAsync(
            path, "config user.email \"snapshot@example.com\"");
        await TestUtilities.RunGitCommandAsync(
            path, "config user.name \"Snapshot Test\"");
        for (var index = 0; index < 5; index++)
        {
            await TestUtilities.WriteAllTextAsync(
                Path.Combine(path, "file.txt"),
                "content " + index);
            await TestUtilities.RunGitCommandAsync(path, "add file.txt");
            await TestUtilities.RunGitCommandAsync(
                path, $"commit -m \"snapshot {index}\"");
        }

        // Repack and prune so every object is packed and no loose object exists.
        // The snapshot's loose fanout optimization can only be observed on this
        // shape; a repository with loose objects would still perform checks.
        await TestUtilities.RunGitCommandAsync(path, "repack -Ad");
        await TestUtilities.RunGitCommandAsync(path, "prune-packed");

        return path;
    }

    private static async Task<string> ReadHeadShaAsync(string path)
    {
        var sha = await TestUtilities.RunGitCommandWithOutputAsync(
            path, "rev-parse HEAD");
        return sha.Trim();
    }

    [Test]
    public async Task PackedCommitReadsReuseDirectorySnapshot()
    {
        var path = await CreatePackedRepositoryAsync();
        try
        {
            var head = await ReadHeadShaAsync(path);
            var fileSystem = new CountingFileSystem(
                new IO.StandardFileSystem(65536));
            using var repository = await Repository.Factory.OpenPrimitiveAsync(
                path, fileSystem);

            // The first read scans the pack directory once to build the
            // snapshot. Every following read must use that snapshot instead of
            // enumerating *.idx again.
            var commit = await repository.GetCommitAsync(
                ContentAddress.Parse(head));
            Assert.That(commit, Is.Not.Null);
            Assert.That(fileSystem.IdxScans, Is.EqualTo(1));

            for (var index = 0; index < 10; index++)
            {
                var again = await repository.GetCommitAsync(
                    ContentAddress.Parse(head));
                Assert.That(again, Is.Not.Null);
            }

            Assert.That(fileSystem.IdxScans, Is.EqualTo(1));
            // The pack existence check is also a snapshot fact: it happens once
            // per snapshot, not once per object lookup.
            Assert.That(fileSystem.PackExistenceChecks, Is.EqualTo(1));
        }
        finally
        {
            TestUtilities.DeleteDirectory(path);
        }
    }

    [Test]
    public async Task PackedRepositorySkipsLooseExistenceChecks()
    {
        var path = await CreatePackedRepositoryAsync();
        try
        {
            var head = await ReadHeadShaAsync(path);
            var fileSystem = new CountingFileSystem(
                new IO.StandardFileSystem(65536));
            using var repository = await Repository.Factory.OpenPrimitiveAsync(
                path, fileSystem);

            for (var index = 0; index < 10; index++)
            {
                var commit = await repository.GetCommitAsync(
                    ContentAddress.Parse(head));
                Assert.That(commit, Is.Not.Null);
            }

            // The repository was repacked and pruned, so objects/ has no two-hex
            // fanout directory. Every lookup must skip the loose existence
            // check, not pay for it per commit.
            Assert.That(fileSystem.LooseExistenceChecks, Is.EqualTo(0));
        }
        finally
        {
            TestUtilities.DeleteDirectory(path);
        }
    }

    [Test]
    public async Task MissingObjectRefreshesSnapshotOnce()
    {
        var path = await CreatePackedRepositoryAsync();
        try
        {
            var head = await ReadHeadShaAsync(path);
            var fileSystem = new CountingFileSystem(
                new IO.StandardFileSystem(65536));
            using var repository = await Repository.Factory.OpenPrimitiveAsync(
                path, fileSystem);

            // Prime the snapshot with a real read.
            Assert.That(
                await repository.GetCommitAsync(ContentAddress.Parse(head)),
                Is.Not.Null);
            Assert.That(fileSystem.IdxScans, Is.EqualTo(1));

            // A definitely absent object must not be reported as found. The
            // snapshot is refreshed exactly once to make sure the miss is not a
            // stale directory view, then the miss is returned (R-17).
            var missing = await repository.GetCommitAsync(
                ContentAddress.Parse(
                    "0000000000000000000000000000000000000000"));
            Assert.That(missing, Is.Null);
            Assert.That(fileSystem.IdxScans, Is.EqualTo(2));
        }
        finally
        {
            TestUtilities.DeleteDirectory(path);
        }
    }

    [Test]
    public async Task ObjectAddedAfterSnapshotIsFoundAfterRefresh()
    {
        var path = await CreatePackedRepositoryAsync();
        try
        {
            var fileSystem = new CountingFileSystem(
                new IO.StandardFileSystem(65536));
            using var repository = await Repository.Factory.OpenPrimitiveAsync(
                path, fileSystem);

            // Build the initial snapshot by reading the current head.
            var head = await ReadHeadShaAsync(path);
            Assert.That(
                await repository.GetCommitAsync(ContentAddress.Parse(head)),
                Is.Not.Null);
            Assert.That(fileSystem.IdxScans, Is.EqualTo(1));

            // Add a new commit after the snapshot exists, then repack it into a
            // new pack. The old snapshot cannot contain this object.
            await TestUtilities.WriteAllTextAsync(
                Path.Combine(path, "file.txt"), "after snapshot");
            await TestUtilities.RunGitCommandAsync(path, "add file.txt");
            await TestUtilities.RunGitCommandAsync(
                path, "commit -m \"after snapshot\"");
            await TestUtilities.RunGitCommandAsync(path, "repack -Ad");
            await TestUtilities.RunGitCommandAsync(path, "prune-packed");
            var newHead = await ReadHeadShaAsync(path);
            Assert.That(newHead, Is.Not.EqualTo(head));

            // The miss triggers one refresh; the object is then found without a
            // second refresh. This is the C1/repack acceptance case expressed
            // as a unit test.
            var commit = await repository.GetCommitAsync(
                ContentAddress.Parse(newHead));
            Assert.That(commit, Is.Not.Null);
            Assert.That(fileSystem.IdxScans, Is.EqualTo(2));
        }
        finally
        {
            TestUtilities.DeleteDirectory(path);
        }
    }
}
