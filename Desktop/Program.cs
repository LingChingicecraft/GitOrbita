using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using GitOrbita.Desktop.Remote;

namespace GitOrbita.Desktop;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Contains("--bridge-only"))
        {
            return RunBridgeOnlyAsync().GetAwaiter().GetResult();
        }

        if (args.Contains("--probe-test"))
        {
            return RunProbeTestAsync(args).GetAwaiter().GetResult();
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

        var bridge = BridgeHost.StartAsync().GetAwaiter().GetResult();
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

    private static async Task<int> RunBridgeOnlyAsync()
    {
        await using var bridge = await BridgeHost.StartAsync();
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
