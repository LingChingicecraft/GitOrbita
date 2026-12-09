using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace GitOrbita.Desktop.Diagnostics;

public sealed class ObservedRef
{
    public string Name { get; set; } = string.Empty;

    public string Address { get; set; } = string.Empty;
}

public sealed class RemoteObservation
{
    public DateTimeOffset ObservedAt { get; set; }

    public string RemoteUrl { get; set; } = string.Empty;

    public List<ObservedRef> Refs { get; set; } = new();
}

/// <summary>
/// 历时·外部的观测存储：每个（仓库, 远端）一个 JSON 文件，只写应用目录。
/// </summary>
public static class ObservationStore
{
    private const int MaxObservations = 50;

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
    };

    private static string Root =>
        Path.Combine(AppContext.BaseDirectory, "data", "observations");

    public static IReadOnlyList<RemoteObservation> Load(string repositoryPath, string remoteName)
    {
        try
        {
            var file = FilePath(repositoryPath, remoteName);
            if (!File.Exists(file))
            {
                return Array.Empty<RemoteObservation>();
            }

            var json = File.ReadAllText(file);
            var list = JsonSerializer.Deserialize<List<RemoteObservation>>(json, Options) ??
                       new List<RemoteObservation>();
            return list.OrderBy(o => o.ObservedAt).ToList();
        }
        catch
        {
            return Array.Empty<RemoteObservation>();
        }
    }

    public static void Append(string repositoryPath, string remoteName, RemoteObservation observation)
    {
        try
        {
            var file = FilePath(repositoryPath, remoteName);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);

            var list = Load(repositoryPath, remoteName).ToList();
            list.Add(observation);
            if (list.Count > MaxObservations)
            {
                list = list.Skip(list.Count - MaxObservations).ToList();
            }

            File.WriteAllText(file, JsonSerializer.Serialize(list, Options));
        }
        catch
        {
            // 观测存储是尽力而为，失败不影响诊断结果。
        }
    }

    private static string FilePath(string repositoryPath, string remoteName)
    {
        var key = repositoryPath.Trim().ToLowerInvariant() + "|" + remoteName.Trim().ToLowerInvariant();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))
            .ToLowerInvariant()[..16];
        return Path.Combine(Root, hash + ".json");
    }
}
