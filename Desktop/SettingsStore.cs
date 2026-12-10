using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace GitOrbita.Desktop;

public sealed class AppSettings
{
    public string? SwimlaneRepo { get; set; }

    public string? TrackRepo { get; set; }

    public string? DiagnosticRepo { get; set; }

    public string? DiagnosticRemote { get; set; }

    /// <summary>主题键：dai-lan / shuang-bai / ai-lv / tao-yao。</summary>
    public string Theme { get; set; } = "dai-lan";

    /// <summary>远端主机：用户选择过“不再询问”。</summary>
    public List<string> SuppressedProbeHosts { get; set; } = new();

    /// <summary>命令辅助执行深度：1–4。</summary>
    public int CommandDepth { get; set; } = 1;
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

    // 只写应用目录（D5/C1 的便携承诺）：配置放在可执行文件旁的 data 子目录。
    private static string SettingsPath =>
        Path.Combine(AppContext.BaseDirectory, "data", "settings.json");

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
