using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace GitOrbita.Desktop;

public partial class App : Application
{
    /// <summary>Bridge host shared with the shell; set before the Avalonia lifetime starts.</summary>
    internal static BridgeHost? Bridge { get; set; }

    /// <summary>Optional repository path from --repo (developer convenience).</summary>
    internal static string? InitialRepository { get; set; }

    /// <summary>Optional screenshot path; when set the shell renders itself and exits.</summary>
    internal static string? ScreenshotPath { get; set; }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new MainWindow();
        }

        base.OnFrameworkInitializationCompleted();
    }
}
