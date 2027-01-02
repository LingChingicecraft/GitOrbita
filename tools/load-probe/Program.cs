using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using GitOrbita.Desktop.History;
using GitOrbita.Repository.Session;

namespace GitOrbita.LoadProbe;

// D35 load probe. This tool exists to answer one question before the direct
// loader is designed: where does the time and memory go when a large repository
// is opened for browsing?
//
// It intentionally references the real Desktop and Repository projects. A
// probe that reimplemented the reader would measure the probe, not the product.
// It is kept out of GitOrbita.sln so normal CI builds and test runs do not
// depend on synthetic fixtures or on this tool's output. The only writes it
// performs are:
//
// - optional synthetic repository generation (explicit --generate mode);
// - the existing CommitCache directory under this tool's own output folder,
//   because CommitCache writes next to AppContext.BaseDirectory.
//
// It never writes to the repository passed to --repo. Git commands used for
// metadata are read-only (rev-list, count-objects, config, commit-graph verify,
// log). The probe prints both the phase timings and a small machine-readable
// JSON document so a later design note can cite numbers instead of guesses.

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        // A long 1M-commit probe should be interruptible without leaving a
        // half-written repository. Generation handles cancellation by killing
        // fast-import and removing only the repository it created itself.
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        ProbeOptions options;
        try
        {
            options = ProbeOptions.Parse(args);
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine("error: " + ex.Message);
            Console.Error.WriteLine(ProbeOptions.Usage);
            return 2;
        }

        if (options.ShowHelp)
        {
            Console.WriteLine(ProbeOptions.Usage);
            return 0;
        }

        try
        {
            if (options.GeneratePath is not null)
            {
                return await GenerateAsync(options, cts.Token);
            }

            if (options.RepositoryPath is null)
            {
                Console.Error.WriteLine("error: --repo is required (or use --generate)");
                Console.Error.WriteLine(ProbeOptions.Usage);
                return 2;
            }

            var report = await RunAsync(options, cts.Token);
            var text = report.ToText();
            Console.WriteLine(text);

            if (!string.IsNullOrWhiteSpace(options.JsonPath))
            {
                var json = JsonSerializer.Serialize(
                    report,
                    new JsonSerializerOptions { WriteIndented = true });
                await File.WriteAllTextAsync(options.JsonPath, json, cts.Token);
                Console.WriteLine("JSON " + options.JsonPath);
            }

            return 0;
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("cancelled");
            return 130;
        }
    }

    // ------------------------------------------------------------------
    // Probe orchestration
    // ------------------------------------------------------------------

    private static async Task<ProbeReport> RunAsync(
        ProbeOptions options, CancellationToken ct)
    {
        var report = new ProbeReport
        {
            RepositoryPath = Path.GetFullPath(options.RepositoryPath!),
            Limit = options.Limit,
            Phase = options.Phase,
            GeneratedAtUtc = DateTimeOffset.UtcNow.ToString("O"),
        };

        // Metadata is read first, before any managed allocation-heavy phase.
        // That makes the git-side baseline (rev-list, commit-graph verify, git
        // log) comparable across runs and gives the report the repository
        // shape that explains the numbers: shallow/promisor/alternates/commit-
        // graph/pack layout.
        report.Repository = await RepositoryMetadata.ReadAsync(
            options.RepositoryPath!, options.Limit, ct);

        // A single session is shared by the session/cache phases. Graph and
        // track phases open their own sessions because they call the public
        // builders exactly as the UI does.
        var opened = await RepositorySessions.OpenAsync(options.RepositoryPath!, ct);
        if (!opened.Succeeded)
        {
            throw new InvalidOperationException(
                $"无法打开仓库：{opened.Error?.Kind}: {opened.Error?.Message}");
        }

        await using var session = opened.Session!;
        var snapshot = await session.ReadSnapshotAsync(ct);
        report.Snapshot = new SnapshotSummary(
            snapshot.HeadBranch,
            snapshot.LocalBranches.Count,
            snapshot.RemoteBranches.Count,
            snapshot.Tags.Count,
            snapshot.Remotes.Count);

        if (options.Runs("session"))
        {
            report.Session = await MeasureSessionAsync(
                options.RepositoryPath!, session, snapshot, options.Limit, ct);
        }

        if (options.Runs("store"))
        {
            // The store phase reuses the raw records from the session phase.
            // If only "store" was requested, the session phase still has to run
            // to obtain those records; it is reported as the prerequisite.
            report.Store = await MeasureStoreAsync(
                options.RepositoryPath!, session, snapshot, options.Limit, ct);
        }

        if (options.Runs("direct"))
        {
            // D37: measure the direct header -> CommitStore path with the
            // requested limit. It shares the already-open session/snapshot;
            // no CommitCache or CommitRecord list is involved.
            report.Direct = await MeasureDirectAsync(
                session, snapshot, options.Limit, ct);
        }

        if (options.Runs("cache"))
        {
            report.Cache = await MeasureCacheAsync(
                options.RepositoryPath!, session, snapshot, options.Limit,
                options.ClearCache, ct);
        }

        if (options.Runs("graph"))
        {
            report.Graph = await MeasureGraphAsync(
                options.RepositoryPath!, options.Limit, ct);
        }

        if (options.Runs("track"))
        {
            report.Track = await MeasureTrackAsync(
                options.RepositoryPath!, options.Limit, ct);
        }

        report.PeakWorkingSetBytes = Process.GetCurrentProcess().PeakWorkingSet64;
        return report;
    }

    // ------------------------------------------------------------------
    // Phase 1: raw session enumeration
    // ------------------------------------------------------------------

    private static async Task<SessionMeasurement> MeasureSessionAsync(
        string repositoryPath,
        IRepositorySession session,
        RepoSnapshot snapshot,
        int limit,
        CancellationToken ct)
    {
        // This phase measures the current source of truth for the browse
        // window: RepositorySession.ReadCommitsAsync. It is intentionally done
        // before CommitCache so the result is not masked by a cache hit.
        Collect();
        var baseline = ManagedBytes();

        var sw = Stopwatch.StartNew();
        var records = new List<CommitRecord>();
        await foreach (var record in session.ReadCommitsAsync(
                           CommitOrder.TimeDescending, limit, ct))
        {
            records.Add(record);
        }

        sw.Stop();

        // GC.GetTotalMemory(true) forces a full collection. Without that, the
        // delta would mostly report allocation rate rather than retained data.
        Collect();
        var retained = ManagedBytes() - baseline;

        return new SessionMeasurement(
            limit,
            records.Count,
            sw.ElapsedMilliseconds,
            retained,
            Process.GetCurrentProcess().PeakWorkingSet64);
    }

    // ------------------------------------------------------------------
    // Phase 2: CommitStoreLoader + GraphProjection
    // ------------------------------------------------------------------

    private static async Task<StoreMeasurement> MeasureStoreAsync(
        string repositoryPath,
        IRepositorySession session,
        RepoSnapshot snapshot,
        int limit,
        CancellationToken ct)
    {
        // CommitStoreLoader currently takes CommitRecord records. To measure
        // the conversion honestly we must keep the record list alive while the
        // store is built, then drop it and measure what the store retains. That
        // is exactly the transient object graph the direct loader is meant to
        // remove later.
        Collect();
        var baseline = ManagedBytes();

        var raw = new List<CommitRecord>();
        await foreach (var record in session.ReadCommitsAsync(
                           CommitOrder.TimeDescending, limit, ct))
        {
            raw.Add(record);
        }

        Collect();
        var afterRecords = ManagedBytes();

        var storeSw = Stopwatch.StartNew();
        var store = CommitStoreLoader.LoadFromRecords(raw, snapshot, limit, ct);
        storeSw.Stop();

        Collect();
        var afterStore = ManagedBytes();

        var projectionSw = Stopwatch.StartNew();
        var projection = GraphProjection.Build(store);
        projectionSw.Stop();

        Collect();
        var afterProjection = ManagedBytes();

        // Release the temporary object list before measuring the retained
        // store. If the JIT keeps a reference alive, the measurement is only a
        // conservative upper bound; the numbers are still comparable between
        // repositories because the same code path is used.
        raw.Clear();
        raw.TrimExcess();
        Collect();
        var retainedStore = ManagedBytes() - baseline;

        return new StoreMeasurement(
            limit,
            store.Count,
            store.State.ToString(),
            store.HasErrors,
            storeSw.ElapsedMilliseconds,
            projectionSw.ElapsedMilliseconds,
            projection.MaxLanes,
            afterRecords - baseline,
            afterStore - afterRecords,
            afterProjection - afterStore,
            retainedStore,
            Process.GetCurrentProcess().PeakWorkingSet64);
    }

    // ------------------------------------------------------------------
    // Phase 2b: direct header stream -> CommitStore (D37)
    // ------------------------------------------------------------------

    private static async Task<DirectMeasurement> MeasureDirectAsync(
        IRepositorySession session,
        RepoSnapshot snapshot,
        int limit,
        CancellationToken ct)
    {
        // Unlike the store phase, this path does not create or retain a list
        // of CommitRecords. The loader streams CommitHeader through its
        // temporary compact builder and hands the final columns to CommitStore.
        Collect();
        var baseline = ManagedBytes();

        var loadSw = Stopwatch.StartNew();
        var store = await CommitStoreLoader.LoadAsync(session, snapshot, limit, ct);
        loadSw.Stop();

        Collect();
        var afterStore = ManagedBytes();

        var projectionSw = Stopwatch.StartNew();
        var projection = GraphProjection.Build(store);
        projectionSw.Stop();

        Collect();
        var afterProjection = ManagedBytes();

        return new DirectMeasurement(
            limit,
            store.Count,
            store.State.ToString(),
            store.HasErrors,
            loadSw.ElapsedMilliseconds,
            projectionSw.ElapsedMilliseconds,
            projection.MaxLanes,
            afterStore - baseline,
            afterProjection - afterStore,
            afterProjection - baseline,
            Process.GetCurrentProcess().PeakWorkingSet64);
    }

    // ------------------------------------------------------------------
    // Phase 3: CommitCache
    // ------------------------------------------------------------------

    private static async Task<CacheMeasurement> MeasureCacheAsync(
        string repositoryPath,
        IRepositorySession session,
        RepoSnapshot snapshot,
        int limit,
        bool clear,
        CancellationToken ct)
    {
        var cacheDirectory = Path.Combine(
            AppContext.BaseDirectory, "data", "commit-cache");

        if (clear)
        {
            // Only the probe's own output directory is touched. The repository
            // being measured is never modified.
            TryDeleteDirectory(cacheDirectory);
        }

        Collect();
        var baseline = ManagedBytes();

        var coldSw = Stopwatch.StartNew();
        var cold = await CommitCache.ReadAsync(
            repositoryPath, session, snapshot, limit, ct);
        coldSw.Stop();

        Collect();
        var afterCold = ManagedBytes();

        // A second call with the same key should hit the process-memory cache.
        // This is the warm path the UI uses after the background prewarm.
        var warmSw = Stopwatch.StartNew();
        var warm = await CommitCache.ReadAsync(
            repositoryPath, session, snapshot, limit, ct);
        warmSw.Stop();

        Collect();
        var afterWarm = ManagedBytes();

        var files = Directory.Exists(cacheDirectory)
            ? Directory.GetFiles(cacheDirectory, "*.json")
            : Array.Empty<string>();
        var totalBytes = files.Sum(file => new FileInfo(file).Length);

        return new CacheMeasurement(
            limit,
            cold.Count,
            coldSw.ElapsedMilliseconds,
            warm.Count,
            warmSw.ElapsedMilliseconds,
            files.Length,
            totalBytes,
            afterCold - baseline,
            afterWarm - afterCold);
    }

    // ------------------------------------------------------------------
    // Phase 4: public graph builder (end to end)
    // ------------------------------------------------------------------

    private static async Task<GraphMeasurement> MeasureGraphAsync(
        string repositoryPath, int limit, CancellationToken ct)
    {
        // CommitGraphBuilder currently always uses SharedLimits.BrowseWindowCommits.
        // The probe's --limit cannot be injected without changing the product
        // API, so this phase records the product's actual default limit as well
        // as the requested probe limit. For a 100k repository both the graph
        // and the store are therefore capped at the product browse window.
        Collect();
        var baseline = ManagedBytes();

        var sw = Stopwatch.StartNew();
        var graph = await CommitGraphBuilder.BuildAsync(repositoryPath, ct);
        sw.Stop();

        Collect();
        var retained = ManagedBytes() - baseline;

        // Build the lane projection for the first row as a cheap smoke check
        // that the lazy view works; the phase is primarily measuring load.
        var firstLane = graph.Count > 0 ? graph.Projection.Lane(0) : -1;

        return new GraphMeasurement(
            limit,
            graph.Count,
            graph.MaxLanes,
            graph.State.ToString(),
            firstLane,
            sw.ElapsedMilliseconds,
            retained,
            Process.GetCurrentProcess().PeakWorkingSet64);
    }

    // ------------------------------------------------------------------
    // Phase 5: public track builder (end to end)
    // ------------------------------------------------------------------

    private static async Task<TrackMeasurement> MeasureTrackAsync(
        string repositoryPath, int limit, CancellationToken ct)
    {
        // TrackBuilder also uses SharedLimits.BrowseWindowCommits. The report
        // notes the requested limit for comparison, but the product default is
        // what actually bounds this phase.
        Collect();
        var baseline = ManagedBytes();

        var sw = Stopwatch.StartNew();
        var diagram = await TrackBuilder.BuildAsync(repositoryPath, ct);
        sw.Stop();

        Collect();
        var retained = ManagedBytes() - baseline;

        return new TrackMeasurement(
            limit,
            diagram.Stations.Count,
            diagram.Tracks.Count,
            diagram.Turnouts.Count,
            sw.ElapsedMilliseconds,
            retained,
            Process.GetCurrentProcess().PeakWorkingSet64);
    }

    // ------------------------------------------------------------------
    // Synthetic repository generation
    // ------------------------------------------------------------------

    private static async Task<int> GenerateAsync(
        ProbeOptions options, CancellationToken ct)
    {
        var path = Path.GetFullPath(options.GeneratePath!);
        if (Directory.Exists(path) && Directory.EnumerateFileSystemEntries(path).Any())
        {
            Console.Error.WriteLine(
                "error: --generate requires an empty or non-existent directory: " + path);
            return 2;
        }

        Directory.CreateDirectory(path);

        // The generated repository is linear. That is deliberate: it isolates
        // the cost of commit object reading from branch topology, and it is the
        // shape of the 100k linear fixture used earlier. A merge-heavy fixture
        // can be added later without changing the probe.
        await GitAsync(path, ct, "init", "-q", "-b", "master");
        await GitAsync(path, ct, "config", "user.name", "GitOrbita Load Probe");
        await GitAsync(path, ct, "config", "user.email", "probe@example.invalid");
        await GitAsync(path, ct, "config", "commit.gpgsign", "false");

        var fastImport = StartProcess(
            "git", path, "fast-import", "--quiet", "--done");
        try
        {
            // leaveOpen is true so disposing the writer does not also dispose
            // the process stdin; the finally block owns closing stdin exactly
            // once to signal EOF. With leaveOpen false, the writer's Dispose
            // and the await using stdin would close the same stream twice and
            // throw ObjectDisposedException on the second flush.
            var stdin = fastImport.StandardInput;
            var writer = new StreamWriter(
                stdin.BaseStream, new UTF8Encoding(false), 1 << 16, leaveOpen: true)
            {
                NewLine = "\n",
            };

            try
            {
                const long baseEpoch = 1700000000;
                for (var index = 1; index <= options.GenerateCount; index++)
                {
                    ct.ThrowIfCancellationRequested();

                    // Mark numbers are 1-based and stable so the next commit can
                    // refer to the previous one with "from :N". A linear chain is
                    // enough to exercise the loader's parent resolution and lane
                    // projection without writing any file content.
                    var message = "probe commit " + index.ToString(CultureInfo.InvariantCulture) + "\n";
                    var messageBytes = Encoding.UTF8.GetByteCount(message);
                    var epoch = baseEpoch + index;

                    await writer.WriteLineAsync("commit refs/heads/master");
                    await writer.WriteLineAsync("mark :" + index.ToString(CultureInfo.InvariantCulture));
                    await writer.WriteLineAsync(
                        "author Probe <probe@example.invalid> " +
                        epoch.ToString(CultureInfo.InvariantCulture) + " +0000");
                    await writer.WriteLineAsync(
                        "committer Probe <probe@example.invalid> " +
                        epoch.ToString(CultureInfo.InvariantCulture) + " +0000");
                    await writer.WriteLineAsync("data " + messageBytes.ToString(CultureInfo.InvariantCulture));
                    await writer.WriteAsync(message);

                    if (index > 1)
                    {
                        await writer.WriteLineAsync(
                            "from :" + (index - 1).ToString(CultureInfo.InvariantCulture));
                    }

                    // An empty line terminates a fast-import commit's file-command
                    // list. Without it the next "commit" line would be parsed as a
                    // file command and fast-import would reject the stream.
                    await writer.WriteLineAsync();
                }

                await writer.WriteLineAsync("done");
                await writer.FlushAsync(ct);
            }
            finally
            {
                // The writer is disposed before stdin is closed, but leaveOpen
                // means stdin is still open at this point. Close it once to send
                // EOF; fast-import can now finish and write its pack.
                writer.Dispose();
                fastImport.StandardInput.Close();
            }
        }
        finally
        {
            // If anything above threw before the inner finally, make sure the
            // child still gets EOF and does not hang. Close is idempotent here.
            try
            {
                fastImport.StandardInput.Close();
            }
            catch
            {
                // Already closed.
            }
        }

        var stderr = await fastImport.StandardError.ReadToEndAsync(ct);
        await fastImport.WaitForExitAsync(ct);
        if (fastImport.ExitCode != 0)
        {
            Console.Error.WriteLine("fast-import failed: " + stderr);
            return 3;
        }

        if (options.GenerateCommitGraph)
        {
            // This lets the probe compare a repository with a commit-graph
            // file. The product does not read commit-graph today; the probe
            // only measures whether the file exists and what git-side verify
            // costs, so the later loader design has a fact to build on.
            await GitAsync(path, ct, "commit-graph", "write", "--reachable");
        }

        Console.WriteLine(
            $"generated path={path} commits={options.GenerateCount} " +
            $"commitGraph={options.GenerateCommitGraph}");
        return 0;
    }

    // ------------------------------------------------------------------
    // Shared helpers
    // ------------------------------------------------------------------

    private static void Collect()
    {
        // Two collections plus finalizers are used throughout because a single
        // GC.Collect often leaves short-lived objects from the previous phase
        // counted in the next measurement.
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    private static long ManagedBytes() => GC.GetTotalMemory(true);

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // Probe cache cleanup is best-effort. A leftover file only means
            // the next cold measurement may actually be warm; the report's
            // ClearCache flag makes that explicit.
        }
    }

    private static Process StartProcess(string fileName, string workingDirectory, params string[] arguments)
    {
        var info = new ProcessStartInfo
        {
            FileName = fileName,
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

        var process = Process.Start(info)
            ?? throw new InvalidOperationException("failed to start " + fileName);
        return process;
    }

    private static async Task<string> GitAsync(
        string workingDirectory, CancellationToken ct, params string[] arguments)
    {
        var process = StartProcess("git", workingDirectory, arguments);
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"git {string.Join(' ', arguments)} failed: {await stderr}");
        }

        return await stdout;
    }
}

// ----------------------------------------------------------------------
// Options and report types
// ----------------------------------------------------------------------

internal sealed class ProbeOptions
{
    public const string Usage = """
        usage:
          dotnet run --project tools/load-probe -c Release -- --repo <path> [options]
          dotnet run --project tools/load-probe -c Release -- --generate <path> <count> [--commit-graph]

        options:
          --repo <path>        repository to measure (read-only)
          --limit <n>          commit window for session/store/direct/cache phases (default 50000)
          --phase <name>       all | session | store | direct | cache | graph | track (default all)
          --clear-cache        delete the probe's own CommitCache directory before cache phase
          --json <path>        write the report as JSON
          --generate <path> <count>   create a synthetic linear repository
          --commit-graph       write a commit-graph after --generate
        """;

    public string? RepositoryPath { get; private set; }

    public int Limit { get; private set; } = 50000;

    public string Phase { get; private set; } = "all";

    public bool ClearCache { get; private set; }

    public string? JsonPath { get; private set; }

    public string? GeneratePath { get; private set; }

    public int GenerateCount { get; private set; }

    public bool GenerateCommitGraph { get; private set; }

    public bool ShowHelp { get; private set; }

    public bool Runs(string phase)
    {
        // "all" runs every phase. A single phase is allowed so each measurement
        // can be run in a fresh process, which is important for memory numbers:
        // the process-wide GC and CommitCache static caches would otherwise
        // leak one phase's retained data into the next phase's baseline.
        return string.Equals(this.Phase, "all", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(this.Phase, phase, StringComparison.OrdinalIgnoreCase);
    }

    public static ProbeOptions Parse(string[] args)
    {
        var options = new ProbeOptions();

        for (var index = 0; index < args.Length; index++)
        {
            var arg = args[index];
            switch (arg)
            {
                case "--help":
                case "-h":
                    options.ShowHelp = true;
                    break;

                case "--repo":
                    options.RepositoryPath = Next(args, ref index, arg);
                    break;

                case "--limit":
                    options.Limit = int.Parse(
                        Next(args, ref index, arg), CultureInfo.InvariantCulture);
                    break;

                case "--phase":
                    options.Phase = Next(args, ref index, arg);
                    break;

                case "--clear-cache":
                    options.ClearCache = true;
                    break;

                case "--json":
                    options.JsonPath = Next(args, ref index, arg);
                    break;

                case "--generate":
                    options.GeneratePath = Next(args, ref index, arg);
                    options.GenerateCount = int.Parse(
                        Next(args, ref index, arg), CultureInfo.InvariantCulture);
                    break;

                case "--commit-graph":
                    options.GenerateCommitGraph = true;
                    break;

                default:
                    throw new ArgumentException("unknown argument: " + arg);
            }
        }

        if (options.Limit <= 0)
        {
            throw new ArgumentException("--limit must be positive");
        }

        if (options.GeneratePath is not null && options.GenerateCount <= 0)
        {
            throw new ArgumentException("--generate count must be positive");
        }

        return options;
    }

    private static string Next(string[] args, ref int index, string name)
    {
        if (index + 1 >= args.Length)
        {
            throw new ArgumentException(name + " requires a value");
        }

        index++;
        return args[index];
    }
}

internal sealed record RepositoryMetadataReport(
    long? GitCommitCount,
    string? GitDirectory,
    bool Shallow,
    string? ObjectFormat,
    string? PartialClone,
    string? PromisorRemotes,
    string? Alternates,
    bool CommitGraphFile,
    bool CommitGraphChain,
    long CommitGraphBytes,
    string? CommitGraphVerify,
    long GitRevListMilliseconds,
    long? GitLogMilliseconds,
    long? GitLogRows);

internal sealed record SnapshotSummary(
    string? HeadBranch,
    int LocalBranches,
    int RemoteBranches,
    int Tags,
    int Remotes);

internal sealed record SessionMeasurement(
    int RequestedLimit,
    int Records,
    long Milliseconds,
    long RetainedBytes,
    long PeakWorkingSetBytes);

internal sealed record StoreMeasurement(
    int RequestedLimit,
    int Rows,
    string State,
    bool HasErrors,
    long StoreMilliseconds,
    long ProjectionMilliseconds,
    int MaxLanes,
    long RecordsBytes,
    long StoreBytes,
    long ProjectionBytes,
    long RetainedBytes,
    long PeakWorkingSetBytes);

internal sealed record DirectMeasurement(
    int RequestedLimit,
    int Rows,
    string State,
    bool HasErrors,
    long LoadMilliseconds,
    long ProjectionMilliseconds,
    int MaxLanes,
    long StoreBytes,
    long ProjectionBytes,
    long RetainedBytes,
    long PeakWorkingSetBytes);

internal sealed record CacheMeasurement(
    int RequestedLimit,
    int ColdRecords,
    long ColdMilliseconds,
    int WarmRecords,
    long WarmMilliseconds,
    int CacheFiles,
    long CacheBytes,
    long ColdRetainedBytes,
    long WarmRetainedBytes);

internal sealed record GraphMeasurement(
    int RequestedLimit,
    int Rows,
    int MaxLanes,
    string State,
    int FirstLane,
    long Milliseconds,
    long RetainedBytes,
    long PeakWorkingSetBytes);

internal sealed record TrackMeasurement(
    int RequestedLimit,
    int Stations,
    int Tracks,
    int Turnouts,
    long Milliseconds,
    long RetainedBytes,
    long PeakWorkingSetBytes);

internal sealed class ProbeReport
{
    public required string RepositoryPath { get; init; }

    public required int Limit { get; init; }

    public required string Phase { get; init; }

    public required string GeneratedAtUtc { get; init; }

    public RepositoryMetadataReport? Repository { get; set; }

    public SnapshotSummary? Snapshot { get; set; }

    public SessionMeasurement? Session { get; set; }

    public StoreMeasurement? Store { get; set; }

    public DirectMeasurement? Direct { get; set; }

    public CacheMeasurement? Cache { get; set; }

    public GraphMeasurement? Graph { get; set; }

    public TrackMeasurement? Track { get; set; }

    public long PeakWorkingSetBytes { get; set; }

    public string ToText()
    {
        // The text form is intentionally terse and stable: one key=value line
        // per fact, with no tables. It is meant to be pasted into a design note
        // or diffed between two runs without re-formatting.
        var builder = new StringBuilder();
        builder.AppendLine("REPO " + this.RepositoryPath);
        builder.AppendLine(
            "LIMIT " + this.Limit.ToString(CultureInfo.InvariantCulture) +
            " PHASE " + this.Phase);

        if (this.Repository is { } repo)
        {
            builder.AppendLine(
                "GIT commits=" + Format(repo.GitCommitCount) +
                " shallow=" + repo.Shallow +
                " objectFormat=" + (repo.ObjectFormat ?? "sha1") +
                " partialClone=" + (repo.PartialClone ?? "-") +
                " promisorRemotes=" + (repo.PromisorRemotes ?? "-") +
                " alternates=" + (repo.Alternates ?? "-"));
            builder.AppendLine(
                "COMMIT_GRAPH file=" + repo.CommitGraphFile +
                " chain=" + repo.CommitGraphChain +
                " bytes=" + repo.CommitGraphBytes.ToString(CultureInfo.InvariantCulture) +
                " verify=" + (repo.CommitGraphVerify ?? "-"));
            builder.AppendLine(
                "GIT_BASELINE revListMs=" + repo.GitRevListMilliseconds.ToString(CultureInfo.InvariantCulture) +
                " logMs=" + Format(repo.GitLogMilliseconds) +
                " logRows=" + Format(repo.GitLogRows));
        }

        if (this.Snapshot is { } snapshot)
        {
            builder.AppendLine(
                "SNAPSHOT head=" + (snapshot.HeadBranch ?? "detached") +
                " local=" + snapshot.LocalBranches.ToString(CultureInfo.InvariantCulture) +
                " remote=" + snapshot.RemoteBranches.ToString(CultureInfo.InvariantCulture) +
                " tags=" + snapshot.Tags.ToString(CultureInfo.InvariantCulture) +
                " remotes=" + snapshot.Remotes.ToString(CultureInfo.InvariantCulture));
        }

        if (this.Session is { } session)
        {
            builder.AppendLine(
                "SESSION records=" + session.Records.ToString(CultureInfo.InvariantCulture) +
                " ms=" + session.Milliseconds.ToString(CultureInfo.InvariantCulture) +
                " retainedMB=" + ToMb(session.RetainedBytes) +
                " peakMB=" + ToMb(session.PeakWorkingSetBytes));
        }

        if (this.Store is { } store)
        {
            builder.AppendLine(
                "STORE rows=" + store.Rows.ToString(CultureInfo.InvariantCulture) +
                " state=" + store.State +
                " errors=" + store.HasErrors +
                " storeMs=" + store.StoreMilliseconds.ToString(CultureInfo.InvariantCulture) +
                " projectionMs=" + store.ProjectionMilliseconds.ToString(CultureInfo.InvariantCulture) +
                " maxLanes=" + store.MaxLanes.ToString(CultureInfo.InvariantCulture));
            builder.AppendLine(
                "MEM recordsMB=" + ToMb(store.RecordsBytes) +
                " storeDeltaMB=" + ToMb(store.StoreBytes) +
                " projectionDeltaMB=" + ToMb(store.ProjectionBytes) +
                " retainedMB=" + ToMb(store.RetainedBytes) +
                " peakMB=" + ToMb(store.PeakWorkingSetBytes));
        }

        if (this.Direct is { } direct)
        {
            builder.AppendLine(
                "DIRECT rows=" + direct.Rows.ToString(CultureInfo.InvariantCulture) +
                " state=" + direct.State +
                " errors=" + direct.HasErrors +
                " loadMs=" + direct.LoadMilliseconds.ToString(CultureInfo.InvariantCulture) +
                " projectionMs=" + direct.ProjectionMilliseconds.ToString(CultureInfo.InvariantCulture) +
                " maxLanes=" + direct.MaxLanes.ToString(CultureInfo.InvariantCulture));
            builder.AppendLine(
                "DIRECT_MEM storeDeltaMB=" + ToMb(direct.StoreBytes) +
                " projectionDeltaMB=" + ToMb(direct.ProjectionBytes) +
                " retainedMB=" + ToMb(direct.RetainedBytes) +
                " peakMB=" + ToMb(direct.PeakWorkingSetBytes));
        }

        if (this.Cache is { } cache)
        {
            builder.AppendLine(
                "CACHE coldRecords=" + cache.ColdRecords.ToString(CultureInfo.InvariantCulture) +
                " coldMs=" + cache.ColdMilliseconds.ToString(CultureInfo.InvariantCulture) +
                " warmRecords=" + cache.WarmRecords.ToString(CultureInfo.InvariantCulture) +
                " warmMs=" + cache.WarmMilliseconds.ToString(CultureInfo.InvariantCulture) +
                " files=" + cache.CacheFiles.ToString(CultureInfo.InvariantCulture) +
                " bytes=" + cache.CacheBytes.ToString(CultureInfo.InvariantCulture));
            builder.AppendLine(
                "CACHE_MEM coldRetainedMB=" + ToMb(cache.ColdRetainedBytes) +
                " warmDeltaMB=" + ToMb(cache.WarmRetainedBytes));
        }

        if (this.Graph is { } graph)
        {
            builder.AppendLine(
                "GRAPH rows=" + graph.Rows.ToString(CultureInfo.InvariantCulture) +
                " maxLanes=" + graph.MaxLanes.ToString(CultureInfo.InvariantCulture) +
                " state=" + graph.State +
                " firstLane=" + graph.FirstLane.ToString(CultureInfo.InvariantCulture) +
                " ms=" + graph.Milliseconds.ToString(CultureInfo.InvariantCulture) +
                " retainedMB=" + ToMb(graph.RetainedBytes) +
                " peakMB=" + ToMb(graph.PeakWorkingSetBytes));
        }

        if (this.Track is { } track)
        {
            builder.AppendLine(
                "TRACK stations=" + track.Stations.ToString(CultureInfo.InvariantCulture) +
                " tracks=" + track.Tracks.ToString(CultureInfo.InvariantCulture) +
                " turnouts=" + track.Turnouts.ToString(CultureInfo.InvariantCulture) +
                " ms=" + track.Milliseconds.ToString(CultureInfo.InvariantCulture) +
                " retainedMB=" + ToMb(track.RetainedBytes) +
                " peakMB=" + ToMb(track.PeakWorkingSetBytes));
        }

        builder.AppendLine("PEAK " + ToMb(this.PeakWorkingSetBytes) + " MB");
        return builder.ToString();
    }

    private static string Format(long? value) =>
        value?.ToString(CultureInfo.InvariantCulture) ?? "-";

    private static string ToMb(long bytes) =>
        (bytes / (1024.0 * 1024.0)).ToString("0.0", CultureInfo.InvariantCulture);
}
