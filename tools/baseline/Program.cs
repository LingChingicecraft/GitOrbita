using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.Tasks;
using GitReader;
using GitReader.Structures;

internal static class Program
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public sealed record HeadDump(string Name, string Hash);
    public sealed record BranchDump(string Name, string Hash, bool IsRemote);
    public sealed record AnnotationDump(string? Tagger, string? Message);
    public sealed record TagDump(string Name, string Type, string ObjectHash, string? TagHash, AnnotationDump? Annotation);
    public sealed record StashDump(string Hash, string Committer, string Message);
    public sealed record CommitDump(string Hash, string[] Parents, string Tree, string Author, string Committer, string Message);
    public sealed record TreeEntryDump(string Name, string Hash, int Modes);
    public sealed record FileDump(string Path, string Status, string? IndexHash, string? WorkingTreeHash);
    public sealed record StatusDump(FileDump[] Staged, FileDump[] Unstaged, FileDump[] Untracked);
    public sealed record WorktreeDump(string Name, string Path, string? Head, string? Branch, string Status);
    public sealed record ReflogDump(string Commit, string OldCommit, string Committer, string Message);

    public sealed record Dump(
        string Label,
        string GitPath,
        string[] TryingPaths,
        SortedDictionary<string, string> RemoteUrls,
        HeadDump? Head,
        BranchDump[] Branches,
        TagDump[] Tags,
        StashDump[] Stashes,
        CommitDump[] Commits,
        SortedDictionary<string, TreeEntryDump[]> Trees,
        StatusDump? Status,
        WorktreeDump[] Worktrees,
        ReflogDump[] HeadReflogs,
        string? StatusError,
        string? ReflogError);

    public static async Task<int> Main(string[] args)
    {
        if (args.Length != 4)
        {
            Console.Error.WriteLine("usage: BaselineDump <repoPath> <outputFile> <label> <baseDir>");
            return 2;
        }

        var repoPath = args[0];
        var outputFile = args[1];
        var label = args[2];
        var baseDir = args[3];

        string Rel(string p) =>
            Path.GetRelativePath(baseDir, p).Replace('\\', '/');

        using var repository = await Repository.Factory.OpenStructureAsync(repoPath);

        var remoteUrls = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var kv in repository.RemoteUrls.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            remoteUrls[kv.Key] = kv.Value;
        }

        var head = repository.Head is { } h
            ? new HeadDump(h.Name, h.Head.ToString())
            : null;

        var branches = repository.BranchesAll.Values
            .SelectMany(bs => bs)
            .Select(b => new BranchDump(b.Name, b.Head.ToString(), b.IsRemote))
            .OrderBy(b => b.Name, StringComparer.Ordinal)
            .ThenBy(b => b.Hash, StringComparer.Ordinal)
            .ToArray();

        var tags = new List<TagDump>();
        foreach (var tag in repository.Tags.Values.OrderBy(t => t.Name, StringComparer.Ordinal))
        {
            AnnotationDump? annotation = null;
            if (tag.HasAnnotation)
            {
                try
                {
                    var a = await tag.GetAnnotationAsync();
                    annotation = new AnnotationDump(a.Tagger?.RawFormat, a.Message);
                }
                catch
                {
                    // annotation unavailable
                }
            }

            tags.Add(new TagDump(
                tag.Name,
                tag.Type.ToString(),
                tag.ObjectHash.ToString(),
                tag.TagHash?.ToString(),
                annotation));
        }

        var stashes = repository.Stashes
            .Select(s => new StashDump(s.Hash.ToString(), s.Committer.RawFormat, s.Message))
            .OrderBy(s => s.Hash, StringComparer.Ordinal)
            .ToArray();

        // BFS over all reachable commits.
        var seen = new HashSet<Hash>();
        var queue = new Queue<Hash>();
        void Enqueue(Hash hash)
        {
            if (seen.Add(hash))
            {
                queue.Enqueue(hash);
            }
        }

        if (repository.Head is { } headBranch)
        {
            Enqueue(headBranch.Head);
        }
        foreach (var b in repository.BranchesAll.Values.SelectMany(bs => bs))
        {
            Enqueue(b.Head);
        }
        foreach (var t in repository.Tags.Values)
        {
            Enqueue(t.ObjectHash);
        }
        foreach (var s in repository.Stashes)
        {
            Enqueue(s.Hash);
        }

        var commits = new List<CommitDump>();
        var trees = new SortedDictionary<string, TreeEntryDump[]>(StringComparer.Ordinal);

        while (queue.Count > 0)
        {
            var hash = queue.Dequeue();
            var commit = await repository.GetCommitAsync(hash);
            if (commit is null)
            {
                continue;
            }

            foreach (var parent in commit.parents)
            {
                Enqueue(parent);
            }

            commits.Add(new CommitDump(
                commit.Hash.ToString(),
                commit.parents.Select(p => p.ToString()).ToArray(),
                commit.treeRoot.ToString(),
                commit.Author.RawFormat,
                commit.Committer.RawFormat,
                commit.message));

            var treeKey = commit.treeRoot.ToString();
            if (!trees.ContainsKey(treeKey))
            {
                var root = await commit.GetTreeRootAsync();
                trees[treeKey] = root.Children
                    .Select(c => new TreeEntryDump(c.Name, c.Hash.ToString(), (int)c.Modes))
                    .OrderBy(c => c.Name, StringComparer.Ordinal)
                    .ToArray();
            }
        }

        var sortedCommits = commits
            .OrderBy(c => c.Hash, StringComparer.Ordinal)
            .ToArray();

        StatusDump? status = null;
        string? statusError = null;
        try
        {
            var ws = await repository.GetWorkingDirectoryStatusAsync();
            status = new StatusDump(
                ws.StagedFiles.Select(f => new FileDump(f.Path, f.Status.ToString(), f.IndexHash?.ToString(), f.WorkingTreeHash?.ToString()))
                    .OrderBy(f => f.Path, StringComparer.Ordinal).ToArray(),
                ws.UnstagedFiles.Select(f => new FileDump(f.Path, f.Status.ToString(), f.IndexHash?.ToString(), f.WorkingTreeHash?.ToString()))
                    .OrderBy(f => f.Path, StringComparer.Ordinal).ToArray(),
                ws.UntrackedFiles.Select(f => new FileDump(f.Path, f.Status.ToString(), f.IndexHash?.ToString(), f.WorkingTreeHash?.ToString()))
                    .OrderBy(f => f.Path, StringComparer.Ordinal).ToArray());
        }
        catch (Exception ex)
        {
            statusError = ex.GetType().Name + ": " + ex.Message;
        }

        WorktreeDump[] worktrees;
        try
        {
            worktrees = (await repository.GetWorktreesAsync())
                .Select(w => new WorktreeDump(w.Name, Rel(w.Path), w.Head?.ToString(), w.Branch, w.Status.ToString()))
                .OrderBy(w => w.Name, StringComparer.Ordinal)
                .ToArray();
        }
        catch
        {
            worktrees = Array.Empty<WorktreeDump>();
        }

        ReflogDump[] reflogs = Array.Empty<ReflogDump>();
        string? reflogError = null;
        try
        {
            reflogs = (await repository.GetHeadReflogsAsync())
                .Select(r => new ReflogDump(r.Commit.ToString(), r.OldCommit.ToString(), r.Committer.RawFormat, r.Message))
                .ToArray();
        }
        catch (Exception ex)
        {
            reflogError = ex.GetType().Name + ": " + ex.Message;
        }

        var dump = new Dump(
            label,
            Rel(repository.GitPath),
            repository.TryingPathList.Select(Rel).ToArray(),
            remoteUrls,
            head,
            branches,
            tags.OrderBy(t => t.Name, StringComparer.Ordinal).ToArray(),
            stashes,
            sortedCommits,
            trees,
            status,
            worktrees,
            reflogs,
            statusError,
            reflogError);

        Directory.CreateDirectory(Path.GetDirectoryName(outputFile)!);
        await File.WriteAllTextAsync(outputFile, JsonSerializer.Serialize(dump, Json) + "\n");
        Console.WriteLine($"ok {label} commits={sortedCommits.Length} trees={trees.Count}");
        return 0;
    }
}
