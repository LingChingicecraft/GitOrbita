using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GitOrbita.Repository.Session;

namespace GitOrbita.Desktop.History;

public enum DiffKind
{
    Added,
    Modified,
    Deleted,
}

public sealed class DiffEntry
{
    public required string Path { get; init; }

    public required DiffKind Kind { get; init; }

    public string? OldAddress { get; init; }

    public string? NewAddress { get; init; }

    public string Symbol => this.Kind switch
    {
        DiffKind.Added => "A",
        DiffKind.Deleted => "D",
        _ => "M",
    };

    public string Display => $"{this.Symbol}  {this.Path}";
}

/// <summary>
/// First-cut tree diff against the first parent, via D3 session.
/// Holds the session so blob reads stay valid; dispose when the selection changes.
/// </summary>
public sealed class DiffResult : IDisposable
{
    private const int MaxBlobBytes = 256 * 1024;
    private const int MaxLines = 1200;

    private readonly IRepositorySession session;

    private DiffResult(IRepositorySession session, IReadOnlyList<DiffEntry> entries)
    {
        this.session = session;
        this.Entries = entries;
    }

    public IReadOnlyList<DiffEntry> Entries { get; }

    public void Dispose() => this.session.DisposeAsync().AsTask().GetAwaiter().GetResult();

    public static async Task<DiffResult> BuildAsync(
        string repositoryPath, string commitSha, CancellationToken ct)
    {
        var opened = await RepositorySessions.OpenAsync(repositoryPath, ct);
        if (!opened.Succeeded)
        {
            throw new InvalidOperationException(
                $"无法打开仓库：{opened.Error?.Kind}: {opened.Error?.Message}");
        }

        var session = opened.Session!;
        try
        {
            var commit = await session.ReadCommitAsync(commitSha, ct)
                         ?? throw new InvalidOperationException($"找不到提交：{commitSha}");
            var parent = commit.Parents.FirstOrDefault();
            var delta = await session.ReadTreeDeltaAsync(parent, commitSha, ct);

            var entries = delta
                .Select(d => new DiffEntry
                {
                    Path = d.Path,
                    Kind = d.Kind switch
                    {
                        TreeChangeKind.Added => DiffKind.Added,
                        TreeChangeKind.Deleted => DiffKind.Deleted,
                        _ => DiffKind.Modified,
                    },
                    OldAddress = d.OldAddress,
                    NewAddress = d.NewAddress,
                })
                .ToList();

            return new DiffResult(session, entries);
        }
        catch
        {
            session.DisposeAsync().AsTask().GetAwaiter().GetResult();
            throw;
        }
    }

    public async Task<DiffDocument> BuildDocumentAsync(DiffEntry entry, CancellationToken ct)
    {
        var (oldText, oldBinary) = await this.ReadTextAsync(entry.OldAddress, ct);
        var (newText, newBinary) = await this.ReadTextAsync(entry.NewAddress, ct);

        return oldBinary || newBinary
            ? DiffDocument.Message("（二进制或过大，未显示 diff）")
            : DiffDocument.Create(oldText, newText);
    }

    public async Task<string> BuildTextAsync(DiffEntry entry, CancellationToken ct) =>
        (await this.BuildDocumentAsync(entry, ct)).ToPlainText();

    private async Task<(string? Text, bool Binary)> ReadTextAsync(string? address, CancellationToken ct)
    {
        if (address is null)
        {
            return (null, false);
        }

        var bytes = await this.session.ReadBlobAsync(address, ct);
        if (bytes.Length > MaxBlobBytes || Array.IndexOf(bytes, (byte)0) >= 0)
        {
            return (null, true);
        }

        try
        {
            return (new UTF8Encoding(false, true).GetString(bytes), false);
        }
        catch
        {
            return (null, true);
        }
    }
}

public static class DiffBuilder
{
    public static Task<DiffResult> BuildAsync(
        string repositoryPath, string commitSha, CancellationToken ct) =>
        DiffResult.BuildAsync(repositoryPath, commitSha, ct);
}
