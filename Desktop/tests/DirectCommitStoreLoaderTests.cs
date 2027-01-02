using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using GitOrbita.Desktop.History;
using GitOrbita.Repository.Session;
using NUnit.Framework;

namespace GitOrbita.Desktop.Tests;

// D37 integration tests for the direct CommitStore loader.
//
// The loader must be a drop-in replacement for the record-based v0 path on the
// same window. These tests build a temporary repository (merge + branches +
// packed objects), read the same window twice, and compare every CommitStore
// row/edge/ref field. A successful comparison proves that dropping
// CommitRecord/CommitCache did not change the Kahn row order, the five parent
// states, author/committer timestamps, subjects, or sparse refs.
[TestFixture]
public sealed class DirectCommitStoreLoaderTests
{
    private readonly List<string> tempDirectories = new();

    [TearDown]
    public void TearDown()
    {
        foreach (var directory in this.tempDirectories)
        {
            DeleteDirectory(directory);
        }

        this.tempDirectories.Clear();
    }

    [Test]
    public async Task DirectLoaderMatchesRecordLoaderForFullAndTruncatedWindows()
    {
        var repositoryPath = this.CreateMergeRepository();
        var opened = await RepositorySessions.OpenAsync(repositoryPath);
        Assert.That(opened.Succeeded, Is.True, opened.Error?.Message);
        await using var session = opened.Session!;
        var snapshot = await session.ReadSnapshotAsync();

        foreach (var maxCount in new[] { 2, 4, 100 })
        {
            var records = new List<CommitRecord>();
            await foreach (var record in session.ReadCommitsAsync(
                               CommitOrder.TimeDescending, maxCount))
            {
                records.Add(record);
            }

            var expected = CommitStoreLoader.LoadFromRecords(
                records, snapshot, maxCount, CancellationToken.None);
            var actual = await CommitStoreLoader.LoadAsync(
                session, snapshot, maxCount, CancellationToken.None);

            AssertStoresEqual(expected, actual, $"maxCount={maxCount}");
        }
    }

    private static void AssertStoresEqual(
        CommitStore expected,
        CommitStore actual,
        string label)
    {
        Assert.That(actual.Count, Is.EqualTo(expected.Count), label + " count");
        Assert.That(actual.State, Is.EqualTo(expected.State), label + " state");
        Assert.That(actual.HasErrors, Is.EqualTo(expected.HasErrors), label + " errors");

        for (var row = 0; row < expected.Count; row++)
        {
            var rowLabel = $"{label} row={row}";
            Assert.That(actual.Sha(row), Is.EqualTo(expected.Sha(row)), rowLabel + " sha");
            Assert.That(
                actual.AuthorName(row),
                Is.EqualTo(expected.AuthorName(row)),
                rowLabel + " author name");
            Assert.That(
                actual.AuthorEmail(row),
                Is.EqualTo(expected.AuthorEmail(row)),
                rowLabel + " author email");
            Assert.That(
                actual.AuthorTimestamp(row),
                Is.EqualTo(expected.AuthorTimestamp(row)),
                rowLabel + " author time");
            Assert.That(
                actual.CommitterTimestamp(row),
                Is.EqualTo(expected.CommitterTimestamp(row)),
                rowLabel + " committer time");
            Assert.That(
                actual.Subject(row),
                Is.EqualTo(expected.Subject(row)),
                rowLabel + " subject");

            Assert.That(
                actual.ParentCount(row),
                Is.EqualTo(expected.ParentCount(row)),
                rowLabel + " parent count");
            for (var edge = 0; edge < expected.ParentCount(row); edge++)
            {
                Assert.That(
                    actual.Parent(row, edge),
                    Is.EqualTo(expected.Parent(row, edge)),
                    $"{rowLabel} parent edge={edge}");
            }

            var expectedRefs = expected.Refs(row);
            var actualRefs = actual.Refs(row);
            Assert.That(
                actualRefs.Count,
                Is.EqualTo(expectedRefs.Count),
                rowLabel + " ref count");
            for (var refIndex = 0; refIndex < expectedRefs.Count; refIndex++)
            {
                Assert.That(
                    actualRefs[refIndex],
                    Is.EqualTo(expectedRefs[refIndex]),
                    $"{rowLabel} ref={refIndex}");
            }
        }
    }

    private string CreateMergeRepository()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "GitOrbita-direct-loader-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        this.tempDirectories.Add(directory);

        Git(directory, "init", "-q");
        Git(directory, "symbolic-ref", "HEAD", "refs/heads/main");
        Git(directory, "config", "user.name", "Direct Loader Test");
        Git(directory, "config", "user.email", "loader@example.invalid");
        Git(directory, "config", "commit.gpgsign", "false");

        WriteFile(directory, "initial.txt", "initial\n");
        Git(directory, "add", "initial.txt");
        Git(directory, "commit", "-q", "-m", "initial");

        WriteFile(directory, "main.txt", "main\n");
        Git(directory, "add", "main.txt");
        Git(directory, "commit", "-q", "-m", "main second");

        Git(directory, "checkout", "-q", "-b", "feature", "HEAD~1");
        WriteFile(directory, "feature.txt", "feature\n");
        Git(directory, "add", "feature.txt");
        Git(directory, "commit", "-q", "-m", "feature one");

        Git(directory, "checkout", "-q", "main");
        WriteFile(directory, "main2.txt", "main2\n");
        Git(directory, "add", "main2.txt");
        Git(directory, "commit", "-q", "-m", "main third");
        Git(directory, "merge", "-q", "--no-ff", "feature", "-m", "merge feature");
        Git(directory, "branch", "topic", "HEAD~1");
        Git(directory, "repack", "-q", "-Ad");
        Git(directory, "prune-packed");

        return directory;
    }

    private static void WriteFile(string directory, string name, string content) =>
        File.WriteAllText(Path.Combine(directory, name), content);

    private static string Git(string repositoryPath, params string[] arguments)
    {
        var info = new ProcessStartInfo("git")
        {
            WorkingDirectory = repositoryPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        using var process = Process.Start(info)!;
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

    private static void DeleteDirectory(string path)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                try
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }
                catch
                {
                    // best effort
                }
            }
        }
        catch
        {
            // best effort
        }

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                Directory.Delete(path, true);
                return;
            }
            catch (IOException) when (attempt < 20)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                Thread.Sleep(100);
            }
            catch (UnauthorizedAccessException) when (attempt < 20)
            {
                Thread.Sleep(100);
            }
            catch
            {
                return;
            }
        }
    }
}
