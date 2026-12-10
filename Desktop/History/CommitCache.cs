using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using GitOrbita.Repository;
using GitOrbita.Repository.Session;

namespace GitOrbita.Desktop.History;

/// <summary>
/// Process-memory + on-disk cache for commit enumeration. The key is the
/// repository path plus the current refs fingerprint and requested limit;
/// commit objects are immutable, so a matching key is safe to reuse.
/// </summary>
public static class CommitCache
{
    private const int MemoryCapacity = 4;
    private static readonly object Gate = new();
    private static readonly Dictionary<string, IReadOnlyList<CommitRecord>> Memory =
        new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, Task<IReadOnlyList<CommitRecord>>> InFlight =
        new(StringComparer.Ordinal);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
    };

    private static string CacheDirectory =>
        Path.Combine(AppContext.BaseDirectory, "data", "commit-cache");

    public static Task<IReadOnlyList<CommitRecord>> ReadAsync(
        string repositoryPath,
        IRepositorySession session,
        RepoSnapshot snapshot,
        int maxCount,
        CancellationToken ct)
    {
        var key = BuildKey(repositoryPath, snapshot, maxCount);
        lock (Gate)
        {
            if (Memory.TryGetValue(key, out var memoryHit))
            {
                return Task.FromResult(memoryHit);
            }
        }

        var task = InFlight.GetOrAdd(
            key,
            _ => LoadAsync(key, session, maxCount, ct));
        return AwaitAndReleaseAsync(key, task, ct);
    }

    private static async Task<IReadOnlyList<CommitRecord>> AwaitAndReleaseAsync(
        string key,
        Task<IReadOnlyList<CommitRecord>> task,
        CancellationToken ct)
    {
        try
        {
            return await task.WaitAsync(ct);
        }
        finally
        {
            if (task.IsCompleted)
            {
                InFlight.TryRemove(key, out _);
            }
            else
            {
                _ = task.ContinueWith(
                    completed =>
                    {
                        InFlight.TryRemove(key, out _);
                    },
                    TaskScheduler.Default);
            }
        }
    }

    private static async Task<IReadOnlyList<CommitRecord>> LoadAsync(
        string key,
        IRepositorySession session,
        int maxCount,
        CancellationToken ct)
    {
        var file = CacheFile(key);
        if (File.Exists(file))
        {
            try
            {
                var json = await File.ReadAllTextAsync(file, ct);
                var cached = JsonSerializer.Deserialize<List<CachedCommit>>(json, JsonOptions);
                if (cached is not null)
                {
                    var cachedRecords = cached.Select(FromCache).ToArray();
                    Remember(key, cachedRecords);
                    return cachedRecords;
                }
            }
            catch
            {
                // Corrupt cache is ignored and rebuilt below.
            }
        }

        var records = new List<CommitRecord>();
        await foreach (var record in session.ReadCommitsAsync(
                           CommitOrder.TimeDescending, maxCount, ct))
        {
            records.Add(record);
        }

        Remember(key, records);
        TryWrite(file, records);
        return records;
    }

    private static string BuildKey(string repositoryPath, RepoSnapshot snapshot, int maxCount)
    {
        var refs = new List<string>
        {
            "HEAD=" + (snapshot.HeadAddress ?? string.Empty),
        };
        refs.AddRange(snapshot.LocalBranches.Select(item => item.Name + "=" + item.Address));
        refs.AddRange(snapshot.RemoteBranches.Select(item => item.Name + "=" + item.Address));
        refs.AddRange(snapshot.Tags.Select(item => item.Name + "=" + item.Address));
        refs.Sort(StringComparer.Ordinal);

        var material = Path.GetFullPath(repositoryPath)
            + "\n" + string.Join("\n", refs)
            + "\nmax=" + maxCount;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material)));
    }

    private static string CacheFile(string key) =>
        Path.Combine(CacheDirectory, key + ".json");

    private static void Remember(string key, IReadOnlyList<CommitRecord> records)
    {
        lock (Gate)
        {
            if (Memory.Count >= MemoryCapacity && !Memory.ContainsKey(key))
            {
                Memory.Remove(Memory.Keys.First());
            }

            Memory[key] = records;
        }
    }

    private static void Prune()
    {
        try
        {
            var files = new DirectoryInfo(CacheDirectory)
                .GetFiles("*.json")
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .Skip(12)
                .ToArray();
            foreach (var file in files)
            {
                file.Delete();
            }
        }
        catch
        {
            // Cache pruning is best-effort.
        }
    }

    private static void TryWrite(string file, IReadOnlyList<CommitRecord> records)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var temp = file + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(records.Select(ToCache).ToArray(), JsonOptions));
            File.Move(temp, file, overwrite: true);
            Prune();
        }
        catch
        {
            // Cache persistence is best-effort.
        }
    }
    private sealed class CachedCommit
    {
        public string Sha { get; set; } = string.Empty;
        public string[] Parents { get; set; } = Array.Empty<string>();
        public string TreeRoot { get; set; } = string.Empty;
        public string AuthorName { get; set; } = string.Empty;
        public string? AuthorEmail { get; set; }
        public DateTimeOffset AuthorDate { get; set; }
        public string CommitterName { get; set; } = string.Empty;
        public string? CommitterEmail { get; set; }
        public DateTimeOffset CommitterDate { get; set; }
        public string Subject { get; set; } = string.Empty;
        public string Body { get; set; } = string.Empty;
    }

    private static CachedCommit ToCache(CommitRecord record) =>
        new()
        {
            Sha = record.Sha,
            Parents = record.Parents.ToArray(),
            TreeRoot = record.TreeRoot,
            AuthorName = record.Author.Name,
            AuthorEmail = record.Author.MailAddress,
            AuthorDate = record.Author.Date,
            CommitterName = record.Committer.Name,
            CommitterEmail = record.Committer.MailAddress,
            CommitterDate = record.Committer.Date,
            Subject = record.Subject,
            Body = record.Body,
        };

    private static CommitRecord FromCache(CachedCommit record) =>
        new(
            record.Sha,
            record.Parents,
            record.TreeRoot,
            new Signature(record.AuthorName, record.AuthorEmail, record.AuthorDate),
            new Signature(record.CommitterName, record.CommitterEmail, record.CommitterDate),
            record.Subject,
            record.Body);
}