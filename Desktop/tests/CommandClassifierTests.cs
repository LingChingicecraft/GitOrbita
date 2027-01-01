using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using GitOrbita.Desktop.History;
using GitOrbita.Desktop.Worldline;
using GitOrbita.Repository.Session;
using NUnit.Framework;

namespace GitOrbita.Desktop.Tests;

[TestFixture]
public sealed class CommandClassifierTests
{
    private readonly List<string> tempDirectories = new();

    [TearDown]
    public void TearDown()
    {
        foreach (var directory in this.tempDirectories)
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch
            {
                // Best-effort cleanup; a locked temp directory must not fail a test.
            }
        }

        this.tempDirectories.Clear();
    }

    [Test]
    public async Task ReflogOnlyCommitDoesNotEnterContentsClosure()
    {
        var repo = this.CreateRepository();
        File.WriteAllText(Path.Combine(repo, "reflog-only.txt"), "only in reflog\n");
        Git(repo, "add", "reflog-only.txt");
        Git(repo, "commit", "-q", "-m", "reflog only");
        var reflogSha = Git(repo, "rev-parse", "HEAD").Trim();

        var opened = await RepositorySessions.OpenAsync(repo);
        Assert.That(opened.Succeeded, Is.True, opened.Error?.Message);
        await using var session = opened.Session!;
        var reflogCommit = await session.ReadCommitAsync(reflogSha);
        Assert.That(reflogCommit, Is.Not.Null);

        Git(repo, "reset", "--hard", "HEAD~1");
        var head = Git(repo, "rev-parse", "HEAD").Trim();
        var closure = await session.ReadContentClosureAsync(new[] { head });

        Assert.That(closure.ContentAddresses, Does.Not.Contain(reflogCommit!.TreeRoot));
    }
    [Test]
    public async Task FiftyThousandCommitClosureIsMarkedIncomplete()
    {
        var repo = this.CreateRepositoryWithEmptyCommits(SharedLimits.CheckupWindowCommits + 1);
        var result = await CommandClassifier.ClassifyAsync(
            repo,
            new CommandRequest(CommandKind.ResetMixed));

        Assert.That(result.ModelComplete, Is.False);
    }
    [Test]
    public async Task AddPathKeepsGuarantees()
    {
        var repo = this.CreateRepository();
        File.WriteAllText(Path.Combine(repo, "a.txt"), "one\nmodified\n");

        var result = await CommandClassifier.ClassifyAsync(
            repo,
            new CommandRequest(CommandKind.AddPath, Path: "a.txt"));

        Assert.That(result.Verdict, Is.EqualTo("Advance"));
        Assert.That(result.Detail, Does.Contain("索引"));
    }

    [Test]
    public async Task UnstagePathKeepsGuaranteesWhenWorktreeHasSameContent()
    {
        var repo = this.CreateRepository();
        File.WriteAllText(Path.Combine(repo, "a.txt"), "one\nmodified\n");
        Git(repo, "add", "a.txt");

        var result = await CommandClassifier.ClassifyAsync(
            repo,
            new CommandRequest(CommandKind.UnstagePath, Path: "a.txt"));

        Assert.That(result.Verdict, Is.EqualTo("Advance"));
        Assert.That(result.Detail, Does.Contain("索引"));
    }

    [Test]
    public async Task RestorePathErasesDirtyFile()
    {
        var repo = this.CreateRepository();
        File.WriteAllText(Path.Combine(repo, "a.txt"), "one\nmodified\n");

        var result = await CommandClassifier.ClassifyAsync(
            repo,
            new CommandRequest(CommandKind.RestorePath, Path: "a.txt"));

        Assert.That(result.Verdict, Is.EqualTo("Erase"));
        Assert.That(result.GuaranteesMonotonic, Is.False);
        Assert.That(result.HoldingsMonotonic, Is.False);
        Assert.That(result.Cause, Is.EqualTo("WorktreeContentLost"));
        Assert.That(result.Witness, Does.Contain("lostWorktree"));
    }

    [Test]
    public async Task ResetMixedKeepsWorktree()
    {
        var repo = this.CreateRepository();
        File.WriteAllText(Path.Combine(repo, "a.txt"), "two\n");
        Git(repo, "add", "a.txt");
        Git(repo, "commit", "-q", "-m", "two");

        var result = await CommandClassifier.ClassifyAsync(
            repo,
            new CommandRequest(CommandKind.ResetMixed));

        Assert.That(result.Verdict, Is.Not.EqualTo("Erase"));
        Assert.That(result.Detail, Does.Contain("索引"));
        Assert.That(result.Detail, Does.Contain("工作区"));
    }

    [Test]
    public async Task StashDropRewritesWhenStashExists()
    {
        var repo = this.CreateRepository();
        File.WriteAllText(Path.Combine(repo, "a.txt"), "one\nstashed\n");
        Git(repo, "stash", "push", "-q", "-m", "wip");

        var result = await CommandClassifier.ClassifyAsync(
            repo,
            new CommandRequest(CommandKind.StashDrop));

        Assert.That(result.Verdict, Is.EqualTo("Rewrite"));
        Assert.That(result.Detail, Does.Contain("refs/stash"));
    }

    [Test]
    public async Task PushForceRewritesWhenRemoteTipIsUnique()
    {
        var (repo, _) = this.CreateRepositoryWithAheadRemote();

        var result = await CommandClassifier.ClassifyAsync(
            repo,
            new CommandRequest(CommandKind.PushForce, RemoteName: "origin"));

        Assert.That(result.Verdict, Is.EqualTo("Rewrite"), $"cause={result.Cause}; witness={result.Witness}; detail={result.Detail}");
        Assert.That(result.GuaranteesMonotonic, Is.False);
        Assert.That(result.HoldingsMonotonic, Is.True);
        Assert.That(result.Cause, Is.EqualTo("RefGuaranteeChanged"));
        Assert.That(result.Witness, Does.Contain("refs="));
    }

    [Test]
    public async Task PullMergeAddsMergeCommit()
    {
        var (repo, _) = this.CreateRepositoryWithAheadRemote();

        var result = await CommandClassifier.ClassifyAsync(
            repo,
            new CommandRequest(CommandKind.PullMerge, RemoteName: "origin"));

        Assert.That(result.Verdict, Is.EqualTo("Advance"));
        Assert.That(result.Detail, Does.Contain("合并"));
    }

    [Test]
    public async Task RemovePathDropsPathContent()
    {
        var repo = this.CreateRepository();
        File.WriteAllText(Path.Combine(repo, "a.txt"), "one\nchanged\n");

        var result = await CommandClassifier.ClassifyAsync(
            repo,
            new CommandRequest(CommandKind.RemovePath, Path: "a.txt"));

        Assert.That(result.Verdict, Is.EqualTo("Erase"));
        Assert.That(result.Detail, Does.Contain("删除"));
    }

    [Test]
    public async Task MovePathMigratesTokens()
    {
        var repo = this.CreateRepository();
        File.WriteAllText(Path.Combine(repo, "a.txt"), "one\nchanged\n");

        var result = await CommandClassifier.ClassifyAsync(
            repo,
            new CommandRequest(CommandKind.MovePath, Path: "a.txt", NewPath: "b.txt"));

        Assert.That(result.Detail, Does.Contain("移动"));
        Assert.That(result.Detail, Does.Contain("b.txt"));
    }

    [Test]
    public async Task FetchKeepsLocalWorld()
    {
        var (repo, _) = this.CreateRepositoryWithAheadRemote();

        var result = await CommandClassifier.ClassifyAsync(
            repo,
            new CommandRequest(CommandKind.Fetch, RemoteName: "origin"));

        Assert.That(result.Verdict, Is.EqualTo("Advance"));
        Assert.That(result.Detail, Does.Contain("远端"));
    }
    [Test]
    public async Task StashPopRestoresContentAndDropsReference()
    {
        var repo = this.CreateRepository();
        File.WriteAllText(Path.Combine(repo, "a.txt"), "one\nstashed\n");
        Git(repo, "stash", "push", "-q", "-m", "wip");

        var result = await CommandClassifier.ClassifyAsync(
            repo,
            new CommandRequest(CommandKind.StashPop));

        Assert.That(result.Verdict, Is.EqualTo("Rewrite"), $"cause={result.Cause}; witness={result.Witness}; detail={result.Detail}");
        Assert.That(result.Detail, Does.Contain("工作区"));
    }

    [Test]
    public async Task StashApplyKeepsReference()
    {
        var repo = this.CreateRepository();
        File.WriteAllText(Path.Combine(repo, "a.txt"), "one\nstashed\n");
        Git(repo, "stash", "push", "-q", "-m", "wip");

        var result = await CommandClassifier.ClassifyAsync(
            repo,
            new CommandRequest(CommandKind.StashApply));

        Assert.That(result.Verdict, Is.EqualTo("Advance"));
        Assert.That(result.Detail, Does.Contain("保留"));
    }
    [Test]
    public async Task RemoveCleanTrackedFileKeepsGuarantees()
    {
        var repo = this.CreateRepository();

        var result = await CommandClassifier.ClassifyAsync(
            repo,
            new CommandRequest(CommandKind.RemovePath, Path: "a.txt"));

        Assert.That(result.Verdict, Is.EqualTo("Advance"));
        Assert.That(result.Detail, Does.Contain("没有"));
    }

    [Test]
    public async Task RemoveRemoteRewritesWhenRemoteTipIsUnique()
    {
        var (repo, _) = this.CreateRepositoryWithAheadRemote();

        var result = await CommandClassifier.ClassifyAsync(
            repo,
            new CommandRequest(CommandKind.RemoveRemote, RemoteName: "origin"));

        Assert.That(result.Verdict, Is.EqualTo("Rewrite"), $"cause={result.Cause}; witness={result.Witness}; detail={result.Detail}");
        Assert.That(result.Detail, Does.Contain("移除远端"));
    }
    private string CreateRepository()
    {
        var repo = Path.Combine(Path.GetTempPath(), "gitorbita-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(repo);
        this.tempDirectories.Add(repo);

        Git(repo, "init", "-q");
        Git(repo, "symbolic-ref", "HEAD", "refs/heads/master");
        Git(repo, "config", "user.name", "GitOrbita Tests");
        Git(repo, "config", "user.email", "tests@example.com");

        File.WriteAllText(Path.Combine(repo, "a.txt"), "one\n");
        Git(repo, "add", "a.txt");
        Git(repo, "commit", "-q", "-m", "one");
        return repo;
    }

    private (string Repo, string Remote) CreateRepositoryWithAheadRemote()
    {
        var repo = this.CreateRepository();
        var root = Path.GetDirectoryName(repo)!;
        var remote = Path.Combine(root, "remote-" + Guid.NewGuid().ToString("N") + ".git");
        var other = Path.Combine(root, "other-" + Guid.NewGuid().ToString("N"));
        this.tempDirectories.Add(remote);
        this.tempDirectories.Add(other);

        Git(root, "init", "--bare", "-q", remote);
        Git(repo, "remote", "add", "origin", remote);
        Git(repo, "push", "-q", "-u", "origin", "master");

        Git(root, "clone", "-q", remote, other);
        Git(other, "config", "user.name", "Remote Author");
        Git(other, "config", "user.email", "remote@example.com");
        File.WriteAllText(Path.Combine(other, "remote.txt"), "remote\n");
        Git(other, "add", "remote.txt");
        Git(other, "commit", "-q", "-m", "remote");
        Git(other, "push", "-q", "origin", "master");

        Git(repo, "fetch", "-q", "origin");
        return (repo, remote);
    }

    private string CreateRepositoryWithEmptyCommits(int count)
    {
        var repo = this.CreateRepository();
        var stream = new StringBuilder();
        for (var i = 0; i < count; i++)
        {
            stream.Append("commit refs/heads/bench\n");
            stream.Append("committer GitOrbita Tests <tests@example.com> ")
                .Append(1700000000 + i)
                .Append(" +0000\n");
            stream.Append("data 0\n");
            stream.Append("deleteall\n\n");
        }

        GitWithInput(repo, stream.ToString(), "fast-import");
        Git(repo, "symbolic-ref", "HEAD", "refs/heads/bench");
        return repo;
    }

    private static void GitWithInput(string workingDirectory, string input, params string[] arguments)
    {
        var info = new ProcessStartInfo("git")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        info.Environment["GIT_TERMINAL_PROMPT"] = "0";
        using var process = Process.Start(info)!;
        process.StandardInput.Write(input);
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"git {string.Join(' ', arguments)} failed ({process.ExitCode}): {stderr}{stdout}");
        }
    }
    private static string Git(string workingDirectory, params string[] arguments)
    {
        var info = new ProcessStartInfo("git")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        info.Environment["GIT_TERMINAL_PROMPT"] = "0";
        using var process = Process.Start(info)!;
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"git {string.Join(' ', arguments)} failed ({process.ExitCode}): {stderr}{stdout}");
        }

        return stdout;
    }
}