using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;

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

        var lifetimeArgs = args;
        var repoIndex = Array.IndexOf(args, "--repo");
        if (repoIndex >= 0 && repoIndex + 1 < args.Length)
        {
            App.InitialRepository = args[repoIndex + 1];
            lifetimeArgs = args.Where((_, i) => i != repoIndex && i != repoIndex + 1).ToArray();
        }

        var bridge = BridgeHost.StartAsync().GetAwaiter().GetResult();
        App.Bridge = bridge;
        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(lifetimeArgs);
        }
        finally
        {
            bridge.DisposeAsync().AsTask().GetAwaiter().GetResult();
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
