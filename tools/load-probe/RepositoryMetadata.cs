using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace GitOrbita.LoadProbe;

// Git-side metadata and baseline timings.
//
// The probe uses the git executable only for metadata and for comparison
// baselines. It never asks git to modify the repository. Every command below
// is read-only:
//
//   rev-parse --git-dir
//   rev-list --count --all
//   config --get ...
//   commit-graph verify
//   log --format=%H -n <limit>
//
// The purpose is to answer "what shape is this repository" before looking at
// managed timings. A repository with a commit-graph, a partial-clone filter, or
// an alternates file is not directly comparable to a self-contained linear
// pack, and the probe report must make that visible instead of silently
// averaging the two.
internal static class RepositoryMetadata
{
    public static async Task<RepositoryMetadataReport> ReadAsync(
        string repositoryPath, int limit, CancellationToken ct)
    {
        var gitDirectory = (await GitAsync(repositoryPath, ct, "rev-parse", "--git-dir")).Trim();
        var absoluteGitDirectory = Path.GetFullPath(
            Path.Combine(repositoryPath, gitDirectory));

        // rev-list --count --all is the cheapest complete reachable count and
        // gives a baseline for how many commits the repository actually has.
        // It is timed separately so the report can compare the product's
        // session timing against git's own traversal.
        var revListWatch = Stopwatch.StartNew();
        var revListCount = (await GitAsync(
            repositoryPath, ct, "rev-list", "--count", "--all")).Trim();
        revListWatch.Stop();

        var objectFormat = await TryGitAsync(
            repositoryPath, ct, "config", "--get", "extensions.objectformat");
        var partialClone = await TryGitAsync(
            repositoryPath, ct, "config", "--get", "extensions.partialclone");
        var promisorRemotes = await TryGitAsync(
            repositoryPath, ct, "config", "--get-regexp", "remote\\..*\\.promisor");

        // Shallow is a file marker. It matters because the parent edge states
        // in CommitStore distinguish Missing from Boundary; a shallow
        // repository is the canonical source of Missing edges.
        var shallow = File.Exists(Path.Combine(absoluteGitDirectory, "shallow"));

        // Alternates are a second object store. The current reader does not
        // model them; recording the file makes it clear when a "missing"
        // result is actually an alternates limitation rather than corruption.
        var alternates = File.Exists(
            Path.Combine(absoluteGitDirectory, "objects", "info", "alternates"));

        var graphFile = Path.Combine(
            absoluteGitDirectory, "objects", "info", "commit-graph");
        var graphChain = Path.Combine(
            absoluteGitDirectory, "objects", "info", "commit-graphs", "commit-graph-chain");

        var commitGraphBytes = 0L;
        if (File.Exists(graphFile))
        {
            commitGraphBytes += new FileInfo(graphFile).Length;
        }

        if (File.Exists(graphChain))
        {
            var graphDirectory = Path.GetDirectoryName(graphChain)!;
            commitGraphBytes += Directory.Exists(graphDirectory)
                ? Directory.GetFiles(graphDirectory, "*.graph").Sum(
                    file => new FileInfo(file).Length)
                : 0;
        }

        string? verify = null;
        if (File.Exists(graphFile) || File.Exists(graphChain))
        {
            // verify can report to either stream; keep both so a failure is
            // not silently recorded as "ok" when only the message changed.
            var result = await GitCaptureAsync(
                repositoryPath, ct, "commit-graph", "verify");
            verify = result.ExitCode == 0
                ? "ok"
                : (string.IsNullOrWhiteSpace(result.Stderr)
                    ? result.Stdout.Trim()
                    : result.Stderr.Trim());
        }

        // A raw git traversal baseline. --format=%H avoids the full commit
        // body parse that the product's CommitRecord path performs, so it is a
        // lower bound, not an apples-to-apples comparison. The report labels it
        // as a git baseline rather than as the product's expected time.
        var logWatch = Stopwatch.StartNew();
        var log = await GitCaptureAsync(
            repositoryPath, ct,
            "log", "--format=%H", "-n", limit.ToString(CultureInfo.InvariantCulture));
        logWatch.Stop();
        var logRows = log.ExitCode == 0
            ? log.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length
            : (long?)null;

        return new RepositoryMetadataReport(
            long.TryParse(revListCount, NumberStyles.Integer, CultureInfo.InvariantCulture, out var count)
                ? count
                : null,
            absoluteGitDirectory,
            shallow,
            string.IsNullOrWhiteSpace(objectFormat) ? null : objectFormat.Trim(),
            string.IsNullOrWhiteSpace(partialClone) ? null : partialClone.Trim(),
            promisorRemotes is { Length: > 0 } ? "promisor-remote-configured" : null,
            alternates ? "present" : null,
            File.Exists(graphFile),
            File.Exists(graphChain),
            commitGraphBytes,
            verify,
            revListWatch.ElapsedMilliseconds,
            logWatch.ElapsedMilliseconds,
            logRows);
    }

    private static async Task<string> GitAsync(
        string workingDirectory, CancellationToken ct, params string[] arguments)
    {
        var result = await GitCaptureAsync(workingDirectory, ct, arguments);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"git {string.Join(' ', arguments)} failed: {result.Stderr.Trim()}");
        }

        return result.Stdout;
    }

    private static async Task<string> TryGitAsync(
        string workingDirectory, CancellationToken ct, params string[] arguments)
    {
        var result = await GitCaptureAsync(workingDirectory, ct, arguments);
        return result.ExitCode == 0 ? result.Stdout.Trim() : string.Empty;
    }

    private static async Task<GitResult> GitCaptureAsync(
        string workingDirectory, CancellationToken ct, params string[] arguments)
    {
        var info = new ProcessStartInfo
        {
            FileName = "git",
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

        using var process = Process.Start(info)
            ?? throw new InvalidOperationException("failed to start git");
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        return new GitResult(
            process.ExitCode,
            await stdout,
            await stderr);
    }

    private readonly record struct GitResult(int ExitCode, string Stdout, string Stderr);
}
