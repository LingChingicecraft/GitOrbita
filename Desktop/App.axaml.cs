using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using GitOrbita.Desktop.Theme;

namespace GitOrbita.Desktop;

public partial class App : Application
{
    /// <summary>Bridge host shared with the shell; set before the Avalonia lifetime starts.</summary>
    internal static BridgeHost? Bridge { get; set; }

    /// <summary>Optional repository path from --repo (developer convenience).</summary>
    internal static string? InitialRepository { get; set; }

    /// <summary>Optional screenshot path; when set the shell renders itself and exits.</summary>
    internal static string? ScreenshotPath { get; set; }

    /// <summary>星图调参参数（--starmap / 嵌入资源 / 默认值）。</summary>
    internal static GitOrbita.Desktop.History.StarMapParameters StarMapParameters { get; set; } =
        GitOrbita.Desktop.History.StarMapParameters.Default();

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            ThemeManager.Apply(SettingsStore.Load().Theme);
            desktop.MainWindow = new MainWindow();
        }

        base.OnFrameworkInitializationCompleted();
    }
}
