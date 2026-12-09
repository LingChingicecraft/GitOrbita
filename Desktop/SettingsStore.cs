using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace GitOrbita.Desktop;

public sealed class AppSettings
{
    public string? SwimlaneRepo { get; set; }

    public string? TrackRepo { get; set; }

    /// <summary>远端主机：用户选择过“不再询问”。</summary>
    public List<string> SuppressedProbeHosts { get; set; } = new();
}

/// <summary>
/// Minimal explicit settings store: one JSON file under the user's roaming app data.
/// </summary>
public static class SettingsStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
    };

    private static string SettingsPath =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "GitOrbita",
            "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (!File.Exists(SettingsPath))
            {
                return new AppSettings();
            }

            var json = File.ReadAllText(SettingsPath);
            return JsonSerializer.Deserialize<AppSettings>(json, Options) ?? new AppSettings();
        }
        catch
        {
            return new AppSettings();
        }
    }

    public static void Save(AppSettings settings)
    {
        try
        {
            var directory = Path.GetDirectoryName(SettingsPath)!;
            Directory.CreateDirectory(directory);
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(settings, Options));
        }
        catch
        {
            // Persistence is best-effort; failing to save must not break the app.
        }
    }
}
