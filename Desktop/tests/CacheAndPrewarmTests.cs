using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GitOrbita.Desktop.History;
using GitOrbita.Repository.Session;
using NUnit.Framework;

namespace GitOrbita.Desktop.Tests;

[TestFixture]
public sealed class CacheAndPrewarmTests
{
    private readonly List<string> tempDirectories = new();

    [SetUp]
    public void SetUp()
    {
        PrewarmService.Cancel();
        ClearCacheMemory();
    }

    [TearDown]
    public void TearDown()
    {
        PrewarmService.Cancel();
        ClearCacheMemory();
        foreach (var directory in this.tempDirectories)
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch
            {
            }
        }

        this.tempDirectories.Clear();
    }

    [Test]
    public async Task CommitCacheReadsDiskAfterMemoryClear()
    {
        var repo = this.CreateRepository(3);
        var opened = await RepositorySessions.OpenAsync(repo);
        Assert.That(opened.Succeeded, Is.True, opened.Error?.Message);
        await using var session = opened.Session!;
        var snapshot = await session.ReadSnapshotAsync();

        var first = await CommitCache.ReadAsync(repo, session, snapshot, 10, CancellationToken.None);
        var file = CommitCacheFile(repo, snapshot, 10);
        Assert.That(File.Exists(file), Is.True);

        ClearCommitMemory();
        var writtenAt = File.GetLastWriteTimeUtc(file);
        await Task.Delay(1100);

        var second = await CommitCache.ReadAsync(repo, session, snapshot, 10, CancellationToken.None);

        Assert.That(second.Count, Is.EqualTo(first.Count));
        Assert.That(File.GetLastWriteTimeUtc(file), Is.EqualTo(writtenAt));
    }

    [Test]
    public async Task CommitCacheRefsChangeInvalidatesKey()
    {
        var repo = this.CreateRepository(3);
        var opened = await RepositorySessions.OpenAsync(repo);
        Assert.That(opened.Succeeded, Is.True, opened.Error?.Message);
        await using var session = opened.Session!;
        var beforeSnapshot = await session.ReadSnapshotAsync();
        var before = await CommitCache.ReadAsync(
            repo, session, beforeSnapshot, 10, CancellationToken.None);

        WriteFile(repo, "new.txt", "new\n");
        Git(repo, "add", "new.txt");
        Git(repo, "commit", "-q", "-m", "new commit");

        var reopened = await RepositorySessions.OpenAsync(repo);
        Assert.That(reopened.Succeeded, Is.True, reopened.Error?.Message);
        await using var afterSession = reopened.Session!;
        var afterSnapshot = await afterSession.ReadSnapshotAsync();
        var after = await CommitCache.ReadAsync(
            repo, afterSession, afterSnapshot, 10, CancellationToken.None);

        Assert.That(after.Count, Is.EqualTo(before.Count + 1));
        Assert.That(
            CommitCacheFile(repo, beforeSnapshot, 10),
            Is.Not.EqualTo(CommitCacheFile(repo, afterSnapshot, 10)));
    }

    [Test]
    public async Task CommitCacheLimitsHaveSeparateEntries()
    {
        var repo = this.CreateRepository(4);
        var opened = await RepositorySessions.OpenAsync(repo);
        Assert.That(opened.Succeeded, Is.True, opened.Error?.Message);
        await using var session = opened.Session!;
        var snapshot = await session.ReadSnapshotAsync();

        var two = await CommitCache.ReadAsync(repo, session, snapshot, 2, CancellationToken.None);
        var three = await CommitCache.ReadAsync(repo, session, snapshot, 3, CancellationToken.None);

        Assert.That(two.Count, Is.EqualTo(2));
        Assert.That(three.Count, Is.EqualTo(3));
        Assert.That(
            CommitCacheFile(repo, snapshot, 2),
            Is.Not.EqualTo(CommitCacheFile(repo, snapshot, 3)));
    }

    [Test]
    public async Task CommitCacheCorruptFileIsRebuilt()
    {
        var repo = this.CreateRepository(3);
        var opened = await RepositorySessions.OpenAsync(repo);
        Assert.That(opened.Succeeded, Is.True, opened.Error?.Message);
        await using var session = opened.Session!;
        var snapshot = await session.ReadSnapshotAsync();

        var first = await CommitCache.ReadAsync(repo, session, snapshot, 10, CancellationToken.None);
        var file = CommitCacheFile(repo, snapshot, 10);
        ClearCommitMemory();
        File.WriteAllText(file, "not-json");

        var rebuilt = await CommitCache.ReadAsync(repo, session, snapshot, 10, CancellationToken.None);

        Assert.That(rebuilt.Count, Is.EqualTo(first.Count));
        Assert.That(File.ReadAllText(file).StartsWith("[", StringComparison.Ordinal), Is.True);
    }

    [Test]
    public async Task CommitCacheConcurrentCallsShareOneResult()
    {
        var repo = this.CreateRepository(30);
        var firstOpen = await RepositorySessions.OpenAsync(repo);
        var secondOpen = await RepositorySessions.OpenAsync(repo);
        Assert.That(firstOpen.Succeeded && secondOpen.Succeeded, Is.True);
        await using var firstSession = firstOpen.Session!;
        await using var secondSession = secondOpen.Session!;
        var firstSnapshot = await firstSession.ReadSnapshotAsync();
        var secondSnapshot = await secondSession.ReadSnapshotAsync();

        var tasks = new[]
        {
            CommitCache.ReadAsync(repo, firstSession, firstSnapshot, 30, CancellationToken.None),
            CommitCache.ReadAsync(repo, secondSession, secondSnapshot, 30, CancellationToken.None),
        };
        var results = await Task.WhenAll(tasks);

        Assert.That(results[0].Count, Is.EqualTo(30));
        Assert.That(results[1].Count, Is.EqualTo(30));
        Assert.That(results[0], Is.SameAs(results[1]));
    }

    [Test]
    public async Task CommitCacheCancellationDoesNotPoisonInFlight()
    {
        var repo = this.CreateRepository(3);
        var opened = await RepositorySessions.OpenAsync(repo);
        Assert.That(opened.Succeeded, Is.True, opened.Error?.Message);
        await using var session = opened.Session!;
        var snapshot = await session.ReadSnapshotAsync();
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();

        Assert.ThrowsAsync<OperationCanceledException>(
            async () => await CommitCache.ReadAsync(
                repo, session, snapshot, 10, canceled.Token));

        var result = await CommitCache.ReadAsync(
            repo, session, snapshot, 10, CancellationToken.None);
        Assert.That(result.Count, Is.EqualTo(3));
    }

    [Test]
    public async Task TreeClosureCacheReadsDiskAndRebuildsCorruption()
    {
        var repo = this.CreateRepository(3);
        var opened = await RepositorySessions.OpenAsync(repo);
        Assert.That(opened.Succeeded, Is.True, opened.Error?.Message);
        await using var session = opened.Session!;
        var snapshot = await session.ReadSnapshotAsync();
        var commits = await CommitCache.ReadAsync(
            repo, session, snapshot, 10, CancellationToken.None);
        var roots = commits
            .Select(record => record.TreeRoot)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var keyMaterial = ContentClosureKey.Build(
            snapshot, Array.Empty<StashInfo>(), SharedLimits.CheckupWindowCommits);

        var first = await TreeClosureCache.ReadAsync(
            session, roots, keyMaterial, CancellationToken.None);
        var file = TreeCacheFile(keyMaterial);
        Assert.That(File.Exists(file), Is.True);

        ClearTreeMemory();
        var writtenAt = File.GetLastWriteTimeUtc(file);
        await Task.Delay(1100);
        var second = await TreeClosureCache.ReadAsync(
            session, roots, keyMaterial, CancellationToken.None);
        Assert.That(second, Is.EquivalentTo(first));
        Assert.That(File.GetLastWriteTimeUtc(file), Is.EqualTo(writtenAt));

        ClearTreeMemory();
        File.WriteAllText(file, "not-json");
        var rebuilt = await TreeClosureCache.ReadAsync(
            session, roots, keyMaterial, CancellationToken.None);
        Assert.That(rebuilt, Is.EquivalentTo(first));
        Assert.That(File.ReadAllText(file).StartsWith("[", StringComparison.Ordinal), Is.True);
    }

    [Test]
    public async Task TreeClosureCacheConcurrentCallsShareOneResult()
    {
        var repo = this.CreateRepository(8);
        var firstOpen = await RepositorySessions.OpenAsync(repo);
        var secondOpen = await RepositorySessions.OpenAsync(repo);
        Assert.That(firstOpen.Succeeded && secondOpen.Succeeded, Is.True);
        await using var firstSession = firstOpen.Session!;
        await using var secondSession = secondOpen.Session!;
        var firstSnapshot = await firstSession.ReadSnapshotAsync();
        var secondSnapshot = await secondSession.ReadSnapshotAsync();
        var commits = await CommitCache.ReadAsync(
            repo, firstSession, firstSnapshot, 10, CancellationToken.None);
        var roots = commits
            .Select(record => record.TreeRoot)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var key = ContentClosureKey.Build(
            firstSnapshot, Array.Empty<StashInfo>(), SharedLimits.CheckupWindowCommits);

        var tasks = new[]
        {
            TreeClosureCache.ReadAsync(
                firstSession, roots, key, CancellationToken.None),
            TreeClosureCache.ReadAsync(
                secondSession, roots, key, CancellationToken.None),
        };
        var results = await Task.WhenAll(tasks);

        Assert.That(results[0], Is.EquivalentTo(results[1]));
        Assert.That(results[0], Is.SameAs(results[1]));
    }

    [Test]
    public async Task OnDemandPrewarmDoesNotWaitForBackgroundDelay()
    {
        var repo = this.CreateRepository(4);
        var commitBefore = CacheFiles("commit-cache");
        var treeBefore = CacheFiles("tree-cache");

        PrewarmService.BeginRepository(repo);
        PrewarmService.WarmForCommand(repo);
        var completed = await WaitUntilAsync(
            () => CacheFiles("commit-cache").Except(commitBefore).Any() &&
                  CacheFiles("tree-cache").Except(treeBefore).Any(),
            TimeSpan.FromSeconds(2));

        Assert.That(completed, Is.True);
        PrewarmService.Cancel();
    }
    [Test]
    public async Task ContentClosureKeyChangesWhenRefsChange()
    {
        var repo = this.CreateRepository(2);
        var opened = await RepositorySessions.OpenAsync(repo);
        Assert.That(opened.Succeeded, Is.True, opened.Error?.Message);
        await using var session = opened.Session!;
        var before = await session.ReadSnapshotAsync();
        var beforeKey = ContentClosureKey.Build(before, Array.Empty<StashInfo>(), SharedLimits.CheckupWindowCommits);

        WriteFile(repo, "change.txt", "change\n");
        Git(repo, "add", "change.txt");
        Git(repo, "commit", "-q", "-m", "change");

        var reopened = await RepositorySessions.OpenAsync(repo);
        Assert.That(reopened.Succeeded, Is.True, reopened.Error?.Message);
        await using var afterSession = reopened.Session!;
        var after = await afterSession.ReadSnapshotAsync();
        var afterKey = ContentClosureKey.Build(after, Array.Empty<StashInfo>(), SharedLimits.CheckupWindowCommits);

        Assert.That(afterKey, Is.Not.EqualTo(beforeKey));
    }

    [Test]
    public async Task BackgroundPrewarmCreatesCommitAndContentCaches()
    {
        var repo = this.CreateRepository(4);
        var commitBefore = CacheFiles("commit-cache");
        var treeBefore = CacheFiles("tree-cache");

        PrewarmService.BeginRepository(repo);
        var completed = await WaitUntilAsync(
            () => CacheFiles("commit-cache").Except(commitBefore).Any() &&
                  CacheFiles("tree-cache").Except(treeBefore).Any(),
            TimeSpan.FromSeconds(20));

        Assert.That(completed, Is.True);
        PrewarmService.Cancel();
    }

    private string CreateRepository(int commits)
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "GitOrbita-cache-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        this.tempDirectories.Add(directory);

        Git(directory, "init", "-q");
        Git(directory, "config", "user.name", "Cache Test");
        Git(directory, "config", "user.email", "cache@example.invalid");
        Git(directory, "config", "commit.gpgsign", "false");

        for (var i = 0; i < commits; i++)
        {
            WriteFile(directory, "file.txt", $"content {i}\n");
            Git(directory, "add", "file.txt");
            Git(directory, "commit", "-q", "-m", $"commit {i}");
        }

        return directory;
    }

    private static void WriteFile(string repositoryPath, string name, string content) =>
        File.WriteAllText(Path.Combine(repositoryPath, name), content);

    private static string Git(string repositoryPath, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo("git")
        {
            WorkingDirectory = repositoryPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"git {string.Join(' ', arguments)} failed: {error}");
        }

        return output;
    }

    private static string CacheDirectory(string name) =>
        Path.Combine(AppContext.BaseDirectory, "data", name);

    private static string[] CacheFiles(string name)
    {
        var directory = CacheDirectory(name);
        return Directory.Exists(directory)
            ? Directory.GetFiles(directory, "*.json")
            : Array.Empty<string>();
    }

    private static string CommitCacheFile(
        string repositoryPath,
        RepoSnapshot snapshot,
        int maxCount)
    {
        var method = typeof(CommitCache).GetMethod(
            "BuildKey", BindingFlags.NonPublic | BindingFlags.Static)!;
        var key = (string)method.Invoke(null, new object[] { repositoryPath, snapshot, maxCount })!;
        return Path.Combine(CacheDirectory("commit-cache"), key + ".json");
    }

    private static string TreeCacheFile(string keyMaterial)
    {
        var key = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(keyMaterial)));
        return Path.Combine(CacheDirectory("tree-cache"), key + ".json");
    }

    private static void ClearCacheMemory()
    {
        ClearCommitMemory();
        ClearTreeMemory();
    }

    private static void ClearCommitMemory()
    {
        ClearDictionary(typeof(CommitCache), "Memory");
        ClearDictionary(typeof(CommitCache), "InFlight");
    }

    private static void ClearTreeMemory()
    {
        ClearDictionary(typeof(TreeClosureCache), "Memory");
        ClearDictionary(typeof(TreeClosureCache), "InFlight");
    }

    private static void ClearDictionary(Type type, string fieldName)
    {
        var field = type.GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Static);
        if (field?.GetValue(null) is IDictionary dictionary)
        {
            dictionary.Clear();
        }
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return true;
            }

            await Task.Delay(100);
        }

        return condition();
    }
}
