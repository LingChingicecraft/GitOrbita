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
using GitOrbita.Repository.Session;

namespace GitOrbita.Desktop.History;

/// <summary>
/// Cache for the tree/blob closure. Commit and tree objects are immutable;
/// the caller supplies a refs-based key that also covers the commit limit.
/// </summary>
public static class TreeClosureCache
{
    private const int MemoryCapacity = 4;
    private static readonly object Gate = new();
    private static readonly Dictionary<string, string[]> Memory = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, Task<string[]>> InFlight =
        new(StringComparer.Ordinal);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
    };

    private static string CacheDirectory =>
        Path.Combine(AppContext.BaseDirectory, "data", "tree-cache");

    public static Task<string[]> ReadAsync(
        IRepositorySession session,
        IReadOnlyList<string> treeRoots,
        string keyMaterial,
        CancellationToken ct)
    {
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(keyMaterial)));
        lock (Gate)
        {
            if (Memory.TryGetValue(key, out var memoryHit))
            {
                return Task.FromResult(memoryHit);
            }
        }

        var task = InFlight.GetOrAdd(
            key,
            _ => LoadAsync(key, session, treeRoots, ct));
        return AwaitAndReleaseAsync(key, task, ct);
    }

    private static async Task<string[]> AwaitAndReleaseAsync(
        string key,
        Task<string[]> task,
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

    private static async Task<string[]> LoadAsync(
        string key,
        IRepositorySession session,
        IReadOnlyList<string> treeRoots,
        CancellationToken ct)
    {
        var file = Path.Combine(CacheDirectory, key + ".json");
        if (File.Exists(file))
        {
            try
            {
                var json = await File.ReadAllTextAsync(file, ct);
                var cached = JsonSerializer.Deserialize<string[]>(json, JsonOptions);
                if (cached is not null)
                {
                    Remember(key, cached);
                    return cached;
                }
            }
            catch
            {
                // Corrupt cache is ignored and rebuilt below.
            }
        }

        var closure = await session.ReadTreeClosureAsync(treeRoots, ct);
        var result = closure.ContentAddresses.ToArray();
        Remember(key, result);
        TryWrite(file, result);
        return result;
    }

    private static void Remember(string key, string[] addresses)
    {
        lock (Gate)
        {
            if (Memory.Count >= MemoryCapacity && !Memory.ContainsKey(key))
            {
                Memory.Remove(Memory.Keys.First());
            }

            Memory[key] = addresses;
        }
    }

    private static void TryWrite(string file, string[] addresses)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var temp = file + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(addresses, JsonOptions));
            File.Move(temp, file, overwrite: true);
            Prune();
        }
        catch
        {
            // Cache persistence is best-effort.
        }
    }

    private static void Prune()
    {
        try
        {
            foreach (var file in new DirectoryInfo(CacheDirectory)
                         .GetFiles("*.json")
                         .OrderByDescending(item => item.LastWriteTimeUtc)
                         .Skip(12))
            {
                file.Delete();
            }
        }
        catch
        {
            // Cache pruning is best-effort.
        }
    }
}
