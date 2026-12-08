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

        var bridge = BridgeHost.StartAsync().GetAwaiter().GetResult();
        App.Bridge = bridge;
        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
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
