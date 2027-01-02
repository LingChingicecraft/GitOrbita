using NUnit.Framework;
using GitOrbita.Repository.Session;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

namespace GitOrbita.Repository;

// D37 repository-level parity tests for the lean commit-header stream.
//
// The direct loader is only safe if its window selection and field values match
// the existing CommitRecord path. These tests build a real temporary repository
// (including a merge and a packed object store), read the same windows through
// both APIs, and compare every field that CommitStore consumes. They also pin
// the unusual signature cases that Signature.TryParse accepts, because the new
// parser intentionally mirrors those rules instead of inventing a stricter one.
[TestFixture]
public sealed class SessionCommitHeaderTests
{
    private readonly List<string> tempDirectories = new();

    [TearDown]
    public void TearDown()
    {
        foreach (var directory in this.tempDirectories)
        {
            TestUtilities.DeleteDirectory(directory);
        }

        this.tempDirectories.Clear();
    }

    [Test]
    public async Task DirectHeadersMatchRecordsForBothOrdersAndTruncation()
    {
        var repositoryPath = await this.CreateMergeRepositoryAsync();
        var opened = await RepositorySessions.OpenAsync(repositoryPath);
        Assert.That(opened.Succeeded, Is.True, opened.Error?.Message);
        await using var session = opened.Session!;

        foreach (var order in new[] { CommitOrder.TimeDescending, CommitOrder.Discovery })
        {
            foreach (var limit in new int?[] { 0, 1, 3, 8, 100 })
            {
                var records = new List<CommitRecord>();
                await foreach (var record in session.ReadCommitsAsync(order, limit))
                {
                    records.Add(record);
                }

                var headers = new List<CommitHeader>();
                await foreach (var header in session.ReadCommitHeadersAsync(order, limit))
                {
                    headers.Add(header);
                }

                Assert.That(
                    headers.Count,
                    Is.EqualTo(records.Count),
                    $"count differs for order={order} limit={limit}");

                for (var index = 0; index < records.Count; index++)
                {
                    AssertHeaders(records[index], headers[index], order, limit, index);
                }
            }
        }
    }

    [Test]
    public async Task DirectHeaderMatchesLegacySignatureRules()
    {
        var repositoryPath = await this.CreateRepositoryWithInitialCommitAsync();
        var tree = (await TestUtilities.RunGitCommandWithOutputAsync(
            repositoryPath, "rev-parse HEAD^{tree}")).Trim();

        // This commit exercises spaces inside a name, a negative timezone
        // (which the legacy parser intentionally still computes with its
        // existing TimeSpan combination rule), and a two-line subject before
        // the first blank line. The direct parser must produce the same values
        // as the records path, including the legacy -0430 -> -03:30 result.
        var commitBody =
            $"tree {tree}\n" +
            "author A   B  <a@b> 1700000000 -0430\n" +
            "committer C   D  <c@d> 1700000001 +0530\n" +
            "\n" +
            "subject line 1\n" +
            "subject line 2\n" +
            "\n" +
            "body\n";
        var sha = await this.WriteRawCommitAsync(repositoryPath, commitBody, "raw-commit.txt");
        await TestUtilities.RunGitCommandAsync(repositoryPath, $"update-ref refs/heads/main {sha}");

        var opened = await RepositorySessions.OpenAsync(repositoryPath);
        Assert.That(opened.Succeeded, Is.True, opened.Error?.Message);
        await using var session = opened.Session!;

        var record = await session.ReadCommitAsync(sha);
        Assert.That(record, Is.Not.Null);

        CommitHeader? header = null;
        await foreach (var candidate in session.ReadCommitHeadersAsync(
                           CommitOrder.TimeDescending, 10))
        {
            if (candidate.Sha.ToString() == sha)
            {
                header = candidate;
                break;
            }
        }

        Assert.That(header, Is.Not.Null);
        var value = header!.Value;

        Assert.That(value.AuthorName, Is.EqualTo("A B"));
        Assert.That(value.AuthorEmail, Is.EqualTo("a@b"));
        Assert.That(value.AuthorSeconds, Is.EqualTo(1700000000));
        Assert.That(value.AuthorOffsetMinutes, Is.EqualTo((short)-210));
        Assert.That(value.CommitterSeconds, Is.EqualTo(1700000001));
        Assert.That(value.CommitterOffsetMinutes, Is.EqualTo((short)330));
        Assert.That(value.Subject, Is.EqualTo("subject line 1 subject line 2"));

        Assert.That(record!.Author.Name, Is.EqualTo(value.AuthorName));
        Assert.That(record.Author.MailAddress, Is.EqualTo(value.AuthorEmail));
        Assert.That(record.Author.Date.ToUnixTimeSeconds(), Is.EqualTo(value.AuthorSeconds));
        Assert.That(
            checked((short)(int)record.Author.Date.Offset.TotalMinutes),
            Is.EqualTo(value.AuthorOffsetMinutes));
        Assert.That(record.Committer.Date.ToUnixTimeSeconds(), Is.EqualTo(value.CommitterSeconds));
        Assert.That(
            checked((short)(int)record.Committer.Date.Offset.TotalMinutes),
            Is.EqualTo(value.CommitterOffsetMinutes));
        Assert.That(record.Subject, Is.EqualTo(value.Subject));
    }

    [Test]
    public async Task DirectHeaderSupportsEmaillessSignature()
    {
        var repositoryPath = await this.CreateRepositoryWithInitialCommitAsync();
        var tree = (await TestUtilities.RunGitCommandWithOutputAsync(
            repositoryPath, "rev-parse HEAD^{tree}")).Trim();

        var commitBody =
            $"tree {tree}\n" +
            "author Solo 1700000000 +0000\n" +
            "committer Solo 1700000000 +0000\n" +
            "\n" +
            "no email\n";
        var sha = await this.WriteRawCommitAsync(
            repositoryPath, commitBody, "raw-no-mail.txt", literally: true);
        await TestUtilities.RunGitCommandAsync(repositoryPath, $"update-ref refs/heads/main {sha}");

        var opened = await RepositorySessions.OpenAsync(repositoryPath);
        Assert.That(opened.Succeeded, Is.True, opened.Error?.Message);
        await using var session = opened.Session!;

        CommitHeader? header = null;
        await foreach (var candidate in session.ReadCommitHeadersAsync(
                           CommitOrder.TimeDescending, 10))
        {
            if (candidate.Sha.ToString() == sha)
            {
                header = candidate;
                break;
            }
        }

        Assert.That(header, Is.Not.Null);
        Assert.That(header!.Value.AuthorName, Is.EqualTo("Solo"));
        Assert.That(header.Value.AuthorEmail, Is.Null);
        Assert.That(header.Value.Subject, Is.EqualTo("no email"));
    }

    private static void AssertHeaders(
        CommitRecord record,
        CommitHeader header,
        CommitOrder order,
        int? limit,
        int index)
    {
        var label = $"order={order} limit={limit} index={index}";

        Assert.That(header.Sha.ToString(), Is.EqualTo(record.Sha), label);
        Assert.That(header.Parents.Length, Is.EqualTo(record.Parents.Count), label);
        for (var parentIndex = 0; parentIndex < header.Parents.Length; parentIndex++)
        {
            Assert.That(
                header.Parents[parentIndex].ToString(),
                Is.EqualTo(record.Parents[parentIndex]),
                label);
        }

        Assert.That(header.AuthorName, Is.EqualTo(record.Author.Name), label);
        Assert.That(header.AuthorEmail, Is.EqualTo(record.Author.MailAddress), label);
        Assert.That(header.AuthorSeconds, Is.EqualTo(record.Author.Date.ToUnixTimeSeconds()), label);
        Assert.That(
            header.AuthorOffsetMinutes,
            Is.EqualTo(checked((short)(int)record.Author.Date.Offset.TotalMinutes)),
            label);
        Assert.That(
            header.CommitterSeconds,
            Is.EqualTo(record.Committer.Date.ToUnixTimeSeconds()),
            label);
        Assert.That(
            header.CommitterOffsetMinutes,
            Is.EqualTo(checked((short)(int)record.Committer.Date.Offset.TotalMinutes)),
            label);
        Assert.That(header.Subject, Is.EqualTo(record.Subject), label);
    }

    private async Task<string> WriteRawCommitAsync(
        string repositoryPath,
        string content,
        string fileName,
        bool literally = false)
    {
        var filePath = Path.Combine(repositoryPath, fileName);
        await File.WriteAllTextAsync(filePath, content);
        var literallyArgument = literally ? " --literally" : string.Empty;
        var output = await TestUtilities.RunGitCommandWithOutputAsync(
            repositoryPath, $"hash-object -t commit -w{literallyArgument} \"{fileName}\"");
        return output.Trim();
    }

    private async Task<string> CreateRepositoryWithInitialCommitAsync()
    {
        var directory = this.CreateTempDirectory();
        await TestUtilities.RunGitCommandAsync(directory, "init -q");
        await TestUtilities.RunGitCommandAsync(directory, "symbolic-ref HEAD refs/heads/main");
        await TestUtilities.RunGitCommandAsync(directory, "config user.name \"Direct Test\"");
        await TestUtilities.RunGitCommandAsync(directory, "config user.email \"direct@example.invalid\"");
        await TestUtilities.RunGitCommandAsync(directory, "config commit.gpgsign false");

        await File.WriteAllTextAsync(Path.Combine(directory, "file.txt"), "initial\n");
        await TestUtilities.RunGitCommandAsync(directory, "add file.txt");
        await TestUtilities.RunGitCommandAsync(directory, "commit -q -m \"initial\"");
        return directory;
    }

    private async Task<string> CreateMergeRepositoryAsync()
    {
        var directory = await this.CreateRepositoryWithInitialCommitAsync();

        // Main line: initial -> second, then a feature branch, then a merge and
        // a second branch tip. Repacking exercises the packed-object reader;
        // keeping the repository otherwise small makes failures readable.
        await File.WriteAllTextAsync(Path.Combine(directory, "main.txt"), "main\n");
        await TestUtilities.RunGitCommandAsync(directory, "add main.txt");
        await TestUtilities.RunGitCommandAsync(directory, "commit -q -m \"main second\"");

        await TestUtilities.RunGitCommandAsync(directory, "checkout -q -b feature HEAD~1");
        await File.WriteAllTextAsync(Path.Combine(directory, "feature.txt"), "feature\n");
        await TestUtilities.RunGitCommandAsync(directory, "add feature.txt");
        await TestUtilities.RunGitCommandAsync(directory, "commit -q -m \"feature one\"");

        await TestUtilities.RunGitCommandAsync(directory, "checkout -q main");
        await File.WriteAllTextAsync(Path.Combine(directory, "main2.txt"), "main2\n");
        await TestUtilities.RunGitCommandAsync(directory, "add main2.txt");
        await TestUtilities.RunGitCommandAsync(directory, "commit -q -m \"main third\"");
        await TestUtilities.RunGitCommandAsync(directory, "merge -q --no-ff feature -m \"merge feature\"");
        await TestUtilities.RunGitCommandAsync(directory, "branch topic HEAD~1");
        await TestUtilities.RunGitCommandAsync(directory, "repack -q -Ad");
        await TestUtilities.RunGitCommandAsync(directory, "prune-packed");

        return directory;
    }

    private string CreateTempDirectory()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "GitOrbita-direct-header-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        this.tempDirectories.Add(directory);
        return directory;
    }
}
