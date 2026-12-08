////////////////////////////////////////////////////////////////////////////
//
// GitOrbita - Golden baseline comparison (M0 / C2.2).
//
// Compares this implementation's output against the frozen JSON produced by
// the unmodified upstream GitReader (see tests/golden/README.md).
//
////////////////////////////////////////////////////////////////////////////

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using GitOrbita.Repository.Structures;
using NUnit.Framework;

namespace GitOrbita.Repository;

[TestFixture]
public sealed class GoldenTests
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    // golden 文件 → (夹具 zip, 在解压根下的相对路径)
    private static readonly Dictionary<string, (string Zip, string Relative)> Cases = new(StringComparer.Ordinal)
    {
        ["test1"] = ("test1.zip", "test1"),
        ["test2"] = ("test2.zip", "test2"),
        ["test3"] = ("test3.zip", "test3"),
        ["test4"] = ("test4.zip", "test4"),
        ["test5"] = ("test5.zip", "test5"),
        ["test5-submodule"] = ("test5.zip", "test5/GitReader"),
        ["test6"] = ("test6.zip", "test6/root"),
        ["test6-worktree"] = ("test6.zip", "test6/worktree"),
    };

    private static IEnumerable<string> CaseNames => Cases.Keys.OrderBy(k => k, StringComparer.Ordinal);

    private static string GoldenDirectory =>
        Path.Combine(AppContext.BaseDirectory, "golden");

    private static string ArchivesDirectory =>
        Path.Combine(AppContext.BaseDirectory, "artifacts");

    [TestCaseSource(nameof(CaseNames))]
    public async Task MatchesUpstreamBaseline(string name)
    {
        var (zip, relative) = Cases[name];
        var root = Path.Combine(
            Path.GetTempPath(),
            "GitOrbita_Golden_" + Guid.NewGuid().ToString("N"));

        try
        {
            var extractRoot = Path.Combine(root, Path.GetFileNameWithoutExtension(zip));
            ZipFile.ExtractToDirectory(Path.Combine(ArchivesDirectory, zip), extractRoot);
            var repositoryPath = Path.Combine(
                root, relative.Replace('/', Path.DirectorySeparatorChar));

            var actualJson = await GoldenDumper.DumpAsync(repositoryPath, root, name);
            var expectedJson = await File.ReadAllTextAsync(
                Path.Combine(GoldenDirectory, name + ".json"));

            var actual = JsonNode.Parse(actualJson)!;
            var expected = JsonNode.Parse(expectedJson)!;

            if (!JsonNode.DeepEquals(expected, actual))
            {
                var path = JsonDiff.FindFirstDifference(expected, actual, "$");
                Assert.Fail(
                    $"Golden mismatch at {path}.{Environment.NewLine}" +
                    $"Expected: {expected.ToJsonString(Json)}{Environment.NewLine}" +
                    $"Actual  : {actual.ToJsonString(Json)}");
            }
        }
        finally
        {
            TestUtilities.DeleteDirectory(root);
        }
    }

    private sealed record HeadDump(string Name, string Hash);
    private sealed record BranchDump(string Name, string Hash, bool IsRemote);
    private sealed record AnnotationDump(string? Tagger, string? Message);
    private sealed record TagDump(string Name, string Type, string ObjectHash, string? TagHash, AnnotationDump? Annotation);
    private sealed record StashDump(string Hash, string Committer, string Message);
    private sealed record CommitDump(string Hash, string[] Parents, string Tree, string Author, string Committer, string Message);
    private sealed record TreeEntryDump(string Name, string Hash, int Modes);
    private sealed record FileDump(string Path, string Status, string? IndexHash, string? WorkingTreeHash);
    private sealed record StatusDump(FileDump[] Staged, FileDump[] Unstaged, FileDump[] Untracked);
    private sealed record WorktreeDump(string Name, string Path, string? Head, string? Branch, string Status);
    private sealed record ReflogDump(string Commit, string OldCommit, string Committer, string Message);

    private sealed record Dump(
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

    private static class GoldenDumper
    {
        public static async Task<string> DumpAsync(string repositoryPath, string baseDirectory, string label)
        {
            string Rel(string p) => Path.GetRelativePath(baseDirectory, p).Replace('\\', '/');

            using var repository = await Repository.Factory.OpenStructureAsync(repositoryPath);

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
                    tag.TargetAddress.ToString(),
                    tag.TagHash?.ToString(),
                    annotation));
            }

            var stashes = repository.Stashes
                .Select(s => new StashDump(s.ContentAddress.ToString(), s.Committer.RawFormat, s.Message))
                .OrderBy(s => s.Hash, StringComparer.Ordinal)
                .ToArray();

            var seen = new HashSet<ContentAddress>();
            var queue = new Queue<ContentAddress>();
            void Enqueue(ContentAddress address)
            {
                if (seen.Add(address))
                {
                    queue.Enqueue(address);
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
                Enqueue(t.TargetAddress);
            }
            foreach (var s in repository.Stashes)
            {
                Enqueue(s.ContentAddress);
            }

            var commits = new List<CommitDump>();
            var trees = new SortedDictionary<string, TreeEntryDump[]>(StringComparer.Ordinal);

            while (queue.Count > 0)
            {
                var address = queue.Dequeue();
                var commit = await repository.GetCommitAsync(address);
                if (commit is null)
                {
                    continue;
                }

                foreach (var parent in commit.parents)
                {
                    Enqueue(parent);
                }

                commits.Add(new CommitDump(
                    commit.ContentAddress.ToString(),
                    commit.parents.Select(p => p.ToString()).ToArray(),
                    commit.treeRoot.ToString(),
                    commit.Author.RawFormat,
                    commit.Committer.RawFormat,
                    commit.message));

                var treeKey = commit.treeRoot.ToString();
                if (!trees.ContainsKey(treeKey))
                {
                    var treeRoot = await commit.GetTreeRootAsync();
                    trees[treeKey] = treeRoot.Children
                        .Select(c => new TreeEntryDump(c.Name, c.ContentAddress.ToString(), (int)c.Modes))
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

            return JsonSerializer.Serialize(dump, Json) + "\n";
        }
    }

    private static class JsonDiff
    {
        public static string FindFirstDifference(JsonNode? expected, JsonNode? actual, string path)
        {
            if (expected is null || actual is null)
            {
                return expected is null && actual is null ? path : path;
            }

            if (expected is JsonObject eo && actual is JsonObject ao)
            {
                foreach (var key in eo.Select(kv => kv.Key).Union(ao.Select(kv => kv.Key)).OrderBy(k => k, StringComparer.Ordinal))
                {
                    if (!eo.TryGetPropertyValue(key, out var ev) || !ao.TryGetPropertyValue(key, out var av))
                    {
                        return path + "." + key;
                    }
                    if (!JsonNode.DeepEquals(ev, av))
                    {
                        return FindFirstDifference(ev, av, path + "." + key);
                    }
                }
                return path;
            }

            if (expected is JsonArray ea && actual is JsonArray aa)
            {
                if (ea.Count != aa.Count)
                {
                    return path + ".Length(" + ea.Count + " vs " + aa.Count + ")";
                }
                for (var i = 0; i < ea.Count; i++)
                {
                    if (!JsonNode.DeepEquals(ea[i], aa[i]))
                    {
                        return FindFirstDifference(ea[i], aa[i], path + "[" + i + "]");
                    }
                }
                return path;
            }

            return path;
        }
    }
}
