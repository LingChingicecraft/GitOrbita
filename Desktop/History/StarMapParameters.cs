using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;

namespace GitOrbita.Desktop.History;

public sealed class StarMapLayoutParameters
{
    public double StepDegrees { get; set; } = 7.0;

    public double RadiusMin { get; set; } = 0.08;

    public double RadiusMax { get; set; } = 0.90;

    public double HorizontalScale { get; set; } = 0.45;

    public double VerticalScale { get; set; } = 0.45;

    public int MaxNodes { get; set; } = 3000;

    /// <summary>与盘面无关的垂直厚度（每个点按哈希独立偏移）。</summary>
    public double Thickness { get; set; } = 0.0;

    /// <summary>"angle" = 等角螺线；"archimedean" = 等速螺线；"fermat" = 费马螺线；"index" = 旧的指数写法。</summary>
    public string RadiusMode { get; set; } = "angle";
}

public sealed class StarMapRenderParameters
{
    public double PointSize { get; set; } = 0.012;

    public double MainPointSize { get; set; } = 0.020;

    public double ForkPointSize { get; set; } = 0.030;

    public string PointColor { get; set; } = "#8FD0FF";

    public string MainPointColor { get; set; } = "#E8F4FF";

    public string[] BranchPalette { get; set; } =
    [
        "#FF6B6B", "#FFD166", "#7EE787", "#4DD0E1",
        "#8AB4FF", "#C792EA", "#FF9F80", "#A0E7A0",
    ];

    public string LineColor { get; set; } = "#2A5D8F";

    public double LineOpacity { get; set; } = 0.35;

    public string MergeLineColor { get; set; } = "#233A55";

    public double MergeLineOpacity { get; set; } = 0.25;

    public double CameraZ { get; set; } = 2.8;

    public double ZoomMin { get; set; } = 0.15;

    public double ZoomMax { get; set; } = 12.0;

    public double RotateSensitivity { get; set; } = 0.005;

    public double CoordinateScale { get; set; } = 2.2;

    public double GlowRadius { get; set; } = 0.0;

    public double TrailLength { get; set; } = 0.0;

    /// <summary>是否显示相机附近的提交卡片。只影响前端覆盖层，不触发星图重建。</summary>
    public bool CardsEnabled { get; set; } = true;

    /// <summary>卡片显示距离（相机空间世界距离）。</summary>
    public double CardDistance { get; set; } = 1.0;
}

/// <summary>
/// 星图调参参数。开发时通过 --starmap &lt;path&gt; 读取仓库根目录的 starmap.json；
/// 发布时使用嵌入资源；都没有则用内置默认值。
/// </summary>
public sealed class StarMapUserState
{
    public StarMapLayoutParameters Layout { get; set; } = new();

    public StarMapRenderParameters Render { get; set; } = new();
}

public sealed class StarMapParameters
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public int Version { get; set; } = 1;

    public StarMapLayoutParameters Layout { get; set; } = new();

    public StarMapRenderParameters Render { get; set; } = new();

    /// <summary>参数来源，便于日志：file / embedded / default。</summary>
    public string Source { get; set; } = "default";

    public static StarMapParameters Default() => new();

    public static StarMapParameters Load(string? overridePath)
    {
        if (!string.IsNullOrWhiteSpace(overridePath) && File.Exists(overridePath))
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<StarMapParameters>(
                    File.ReadAllText(overridePath), Options);
                if (parsed is not null)
                {
                    parsed.Source = "file";
                    parsed.Normalize();
                    return parsed;
                }
            }
            catch
            {
                // 落到嵌入资源/默认值。
            }
        }

        try
        {
            var assembly = Assembly.GetExecutingAssembly();
            var name = assembly.GetManifestResourceNames()
                .FirstOrDefault(n => n.EndsWith("starmap.json", StringComparison.OrdinalIgnoreCase));
            if (name is not null)
            {
                using var stream = assembly.GetManifestResourceStream(name);
                if (stream is not null)
                {
                    using var reader = new StreamReader(stream);
                    var parsed = JsonSerializer.Deserialize<StarMapParameters>(reader.ReadToEnd(), Options);
                    if (parsed is not null)
                    {
                        parsed.Source = "embedded";
                        parsed.Normalize();
                        return parsed;
                    }
                }
            }
        }
        catch
        {
            // 落到默认值。
        }

        var fallback = Default();
        fallback.Source = "default";
        return fallback;
    }

    public void Normalize()
    {
        this.Layout ??= new StarMapLayoutParameters();
        this.Render ??= new StarMapRenderParameters();

        this.Layout.StepDegrees = Clamp(this.Layout.StepDegrees, 0.0, 3600.0);
        this.Layout.RadiusMin = Clamp(this.Layout.RadiusMin, 1e-9, 1_000_000.0);
        this.Layout.RadiusMax = Clamp(this.Layout.RadiusMax, this.Layout.RadiusMin + 1e-9, 1_000_000.0);
        this.Layout.HorizontalScale = Clamp(this.Layout.HorizontalScale, 0.0, 1_000_000.0);
        this.Layout.MaxNodes = Math.Clamp(this.Layout.MaxNodes, 1, SharedLimits.RenderMaxNodes);
        this.Layout.RadiusMode = this.Layout.RadiusMode?.Trim().ToLowerInvariant() switch
        {
            "index" => "index",
            "archimedean" or "equal-speed" or "linear" => "archimedean",
            "fermat" => "fermat",
            _ => "angle",
        };

        this.Render.PointSize = Clamp(this.Render.PointSize, 0.00001, 1000.0);
        this.Render.MainPointSize = Clamp(this.Render.MainPointSize, 0.00001, 1000.0);
        this.Render.ForkPointSize = Clamp(this.Render.ForkPointSize, 0.00001, 1000.0);
        if (this.Render.BranchPalette.Length < 8)
        {
            var palette = new List<string>(this.Render.BranchPalette);
            while (palette.Count < 8)
            {
                palette.Add("#8AB4FF");
            }

            this.Render.BranchPalette = palette.ToArray();
        }

        for (var i = 0; i < this.Render.BranchPalette.Length; i++)
        {
            if (string.IsNullOrWhiteSpace(this.Render.BranchPalette[i]))
            {
                this.Render.BranchPalette[i] = "#8AB4FF";
            }
        }

        this.Render.MergeLineOpacity = Clamp(this.Render.MergeLineOpacity, 0.0, 1.0);
        this.Render.LineOpacity = Clamp(this.Render.LineOpacity, 0.0, 1.0);
        this.Render.CameraZ = Clamp(this.Render.CameraZ, 0.01, 1_000_000.0);
        this.Render.ZoomMin = Clamp(this.Render.ZoomMin, 0.0001, this.Render.CameraZ);
        this.Render.ZoomMax = Clamp(this.Render.ZoomMax, this.Render.ZoomMin + 0.0001, 1_000_000.0);
        this.Render.RotateSensitivity = Clamp(this.Render.RotateSensitivity, 0.000001, 10.0);
        this.Render.CoordinateScale = Clamp(this.Render.CoordinateScale, 0.0, 1_000_000.0);
        this.Render.GlowRadius = Clamp(this.Render.GlowRadius, 0.0, 64.0);
        this.Render.TrailLength = Clamp(this.Render.TrailLength, 0.0, 10.0);
        this.Render.CardDistance = Clamp(this.Render.CardDistance, 0.05, 1_000.0);
    }

    public static string UserLayoutPath =>
        Path.Combine(AppContext.BaseDirectory, "data", "starmap-user.json");

    public static StarMapUserState? LoadUserState()
    {
        try
        {
            if (!File.Exists(UserLayoutPath))
            {
                return null;
            }

            var text = File.ReadAllText(UserLayoutPath);
            StarMapUserState? state = null;
            try
            {
                state = JsonSerializer.Deserialize<StarMapUserState>(text, Options);
            }
            catch
            {
            }

            if (state?.Layout is null)
            {
                try
                {
                    var legacy = JsonSerializer.Deserialize<StarMapLayoutParameters>(text, Options);
                    if (legacy is not null)
                    {
                        state = new StarMapUserState { Layout = legacy };
                    }
                }
                catch
                {
                }
            }

            if (state?.Layout is null)
            {
                return null;
            }

            var holder = new StarMapParameters
            {
                Layout = state.Layout,
                Render = state.Render ?? new StarMapRenderParameters(),
            };
            holder.Normalize();
            return new StarMapUserState
            {
                Layout = holder.Layout,
                Render = holder.Render,
            };
        }
        catch
        {
            return null;
        }
    }

    public static void SaveUserState(
        StarMapLayoutParameters layout,
        StarMapRenderParameters render)
    {
        try
        {
            var directory = Path.GetDirectoryName(UserLayoutPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.WriteAllText(
                UserLayoutPath,
                JsonSerializer.Serialize(new StarMapUserState { Layout = layout, Render = render }, Options));
        }
        catch
        {
            // 保存失败不影响当前会话。
        }
    }

    public static StarMapLayoutParameters? LoadUserLayout() => LoadUserState()?.Layout;

    public static void SaveUserLayout(StarMapLayoutParameters layout)
    {
        var state = LoadUserState();
        SaveUserState(layout, state?.Render ?? new StarMapRenderParameters());
    }

    private static double Clamp(double value, double min, double max) =>
        double.IsFinite(value) ? Math.Clamp(value, min, max) : min;
}
