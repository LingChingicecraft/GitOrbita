using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using GitOrbita.Desktop.History;
using GitOrbita.Desktop.Worldline;
using GitOrbita.Desktop.Remote;
using GitOrbita.Repository.Session;

namespace GitOrbita.Desktop;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Contains("--bridge-only"))
        {
            return RunBridgeOnlyAsync(args).GetAwaiter().GetResult();
        }

        if (args.Contains("--probe-test"))
        {
            return RunProbeTestAsync(args).GetAwaiter().GetResult();
        }

        if (args.Contains("--session-test"))
        {
            return RunSessionTestAsync(args).GetAwaiter().GetResult();
        }

        if (args.Contains("--worldline-test"))
    {
        return RunWorldlineTestAsync(args).GetAwaiter().GetResult();
    }

    if (args.Contains("--evo-test"))
        {
            return RunEvolutionTestAsync(args).GetAwaiter().GetResult();
        }

        var lifetimeArgs = args.ToList();

        string? TakeArg(string name)
        {
            var index = lifetimeArgs.IndexOf(name);
            if (index < 0 || index + 1 >= lifetimeArgs.Count)
            {
                return null;
            }

            var value = lifetimeArgs[index + 1];
            lifetimeArgs.RemoveRange(index, 2);
            return value;
        }

        App.InitialRepository = TakeArg("--repo");
        App.ScreenshotPath = TakeArg("--screenshot");
        App.StarMapParameters = StarMapParameters.Load(TakeArg("--starmap"));

        var bridge = BridgeHost.StartAsync(
            App.InitialRepository ?? SettingsStore.Load().SwimlaneRepo,
            App.StarMapParameters).GetAwaiter().GetResult();
        App.Bridge = bridge;
        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(lifetimeArgs.ToArray());
        }
        finally
        {
            bridge.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        return 0;
    }

    private static async Task<int> RunEvolutionTestAsync(string[] args)
    {
        var index = Array.IndexOf(args, "--evo-test");
        if (index < 0 || index + 2 >= args.Length)
        {
            Console.Error.WriteLine("usage: --evo-test <repositoryPath> <remoteName>");
            return 2;
        }

        var result = await Diagnostics.EvolutionDiagnostic.RunAsync(
            args[index + 1], args[index + 2], CancellationToken.None);

        Console.WriteLine(
            $"applicability={result.Applicability} findings={result.Findings.Count} scope={result.ScopeDescription}");
        if (!string.IsNullOrEmpty(result.ApplicabilityReason))
        {
            Console.WriteLine("reason: " + result.ApplicabilityReason);
        }

        foreach (var finding in result.Findings.Take(20))
        {
            Console.WriteLine($"{finding.Title} · {finding.Detail}");
        }

        return 0;
    }

    private static async Task<int> RunSessionTestAsync(string[] args)
    {
        var index = Array.IndexOf(args, "--session-test");
        if (index < 0 || index + 1 >= args.Length)
        {
            Console.Error.WriteLine("usage: --session-test <repositoryPath>");
            return 2;
        }

        var opened = await RepositorySessions.OpenAsync(args[index + 1]);
        if (!opened.Succeeded)
        {
            Console.WriteLine($"error={opened.Error?.Kind}: {opened.Error?.Message}");
            return 3;
        }

        await using var session = opened.Session!;
        var snapshot = await session.ReadSnapshotAsync();
        Console.WriteLine(
            $"path={session.Identity.Path} head={session.Identity.HeadBranch} sha={session.Identity.HeadAddress}");
        Console.WriteLine(
            $"local={snapshot.LocalBranches.Count} remoteBranches={snapshot.RemoteBranches.Count} " +
            $"tags={snapshot.Tags.Count} remotes={snapshot.Remotes.Count}");

        foreach (var remote in snapshot.Remotes)
        {
            var sync = await session.ReadSyncAsync(remote.Name);
            Console.WriteLine(
                $"sync {remote.Name}: local={sync.LocalTip} tracking={sync.RemoteTrackingTip} note={sync.Note}");
        }

        var shown = 0;
        await foreach (var commit in session.ReadCommitsAsync(CommitOrder.TimeDescending, 3))
        {
            Console.WriteLine($"commit {commit.Sha[..7]} {commit.Subject}");
            shown++;
        }

        Console.WriteLine($"commits-shown={shown}");
        var working = await session.ReadWorkingTreeAsync();
        Console.WriteLine(
            $"working: staged={working.StagedFiles.Count} unstaged={working.UnstagedFiles.Count} " +
            $"untracked={working.UntrackedFiles.Count}");

        return 0;
    }

    private static async Task<int> RunProbeTestAsync(string[] args)
    {
        var index = Array.IndexOf(args, "--probe-test");
        if (index < 0 || index + 2 >= args.Length)
        {
            Console.Error.WriteLine("usage: --probe-test <repositoryPath> <remoteName> [--allow-credential]");
            return 2;
        }

        var repositoryPath = args[index + 1];
        var remoteName = args[index + 2];
        var allowCredential = args.Contains("--allow-credential");

        var probe = new GitLsRemoteProbe();
        var result = await probe.ProbeAsync(
            repositoryPath, remoteName, allowCredential, CancellationToken.None);

        Console.WriteLine(
            $"applicability={result.Applicability} failure={result.Failure} refs={result.Refs.Count} " +
            $"symrefs={result.SymbolicRefs.Count} exit={result.ExitCode} ms={result.Duration.TotalMilliseconds:0}");

        foreach (var reference in result.Refs.Take(20))
        {
            Console.WriteLine($"{reference.Address}\t{reference.Name}");
        }

        if (!string.IsNullOrEmpty(result.Message))
        {
            Console.WriteLine("message: " + result.Message);
        }

        return 0;
    }

    private static async Task<int> RunWorldlineTestAsync(string[] args)
    {
        var index = Array.IndexOf(args, "--worldline-test");
        if (index < 0 || index + 2 >= args.Length)
        {
            Console.Error.WriteLine(
                "usage: --worldline-test <repositoryPath> <commit|branch-delete|reset-soft|reset-mixed|reset-hard|clean|checkout|add|unstage|restore|push-force> [branch/path/remote]");
            return 2;
        }

        var repositoryPath = args[index + 1];
        var command = args[index + 2].ToLowerInvariant();
        var branch = index + 3 < args.Length ? args[index + 3] : null;
        string? path = null;
        string? remote = null;

        CommandKind kind;
        switch (command)
        {
            case "commit":
                kind = CommandKind.Commit;
                break;
            case "branch-delete":
                kind = CommandKind.DeleteBranch;
                break;
            case "reset-soft":
                kind = CommandKind.ResetSoft;
                break;
            case "reset-mixed":
                kind = CommandKind.ResetMixed;
                break;
            case "add":
                kind = CommandKind.AddPath;
                path = branch;
                break;
            case "unstage":
                kind = CommandKind.UnstagePath;
                path = branch;
                break;
            case "restore":
                kind = CommandKind.RestorePath;
                path = branch;
                break;
            case "push-force":
                kind = CommandKind.PushForce;
                remote = branch;
                break;
            case "stash-drop":
                kind = CommandKind.StashDrop;
                break;
            case "fetch":
                kind = CommandKind.Fetch;
                remote = branch;
                break;
            case "reset-hard":
                kind = CommandKind.ResetHard;
                break;
            case "clean":
                kind = CommandKind.CleanUntracked;
                break;
            case "checkout":
                kind = CommandKind.Checkout;
                break;
            default:
                Console.Error.WriteLine($"unknown command: {command}");
                return 2;
        }

        var result = await CommandClassifier.ClassifyAsync(
            repositoryPath, new CommandRequest(kind, branch, remote, path));

        Console.WriteLine(
            $"command={command} verdict={result.Verdict} " +
            $"gmon={result.GuaranteesMonotonic} recmon={result.HoldingsMonotonic}");
        Console.WriteLine($"detail={result.Detail}");
        return 0;
    }
    private static async Task<int> RunBridgeOnlyAsync(string[] args)
    {
        var repoIndex = Array.IndexOf(args, "--repo");
        var repoPath = repoIndex >= 0 && repoIndex + 1 < args.Length
            ? args[repoIndex + 1]
            : SettingsStore.Load().SwimlaneRepo;

        var starmapIndex = Array.IndexOf(args, "--starmap");
        var starmapPath = starmapIndex >= 0 && starmapIndex + 1 < args.Length
            ? args[starmapIndex + 1]
            : null;

        await using var bridge = await BridgeHost.StartAsync(
            repoPath, StarMapParameters.Load(starmapPath));
        Console.WriteLine($"READY {bridge.PageUrl}");
        Console.WriteLine($"WS {bridge.WebSocketUrl}");
        Console.Out.Flush();
        await bridge.WaitForShutdownAsync();
        return 0;
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
