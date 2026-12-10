using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Media;
using Avalonia.Styling;

namespace GitOrbita.Desktop.Theme;

public sealed record ThemePalette(
    string Key,
    string DisplayName,
    IReadOnlyDictionary<string, string> Colors);

public static class ThemeManager
{
    public const string DefaultKey = "dai-lan";

    private static readonly Dictionary<string, ThemePalette> Palettes = new(StringComparer.Ordinal)
    {
        ["dai-lan"] = new(
            "dai-lan",
            "黛蓝",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["AppBackground"] = "#05070C",
                ["Surface"] = "#0A1020",
                ["SurfaceRaised"] = "#0D1728",
                ["SurfaceAlt"] = "#0B1730",
                ["SurfaceHover"] = "#0F1B30",
                ["SurfaceRow"] = "#101C33",
                ["SurfaceSelection"] = "#1A2C4A",
                ["Selection"] = "#14233B",
                ["Border"] = "#1B2A44",
                ["BorderStrong"] = "#2A5D8F",
                ["TextPrimary"] = "#CFE3FF",
                ["TextMuted"] = "#8AA4C8",
                ["TextSubtle"] = "#5E7899",
                ["Accent"] = "#11305A",
                ["AccentHover"] = "#1B4E86",
                ["AccentStrong"] = "#2568A8",
                ["AccentText"] = "#EAF4FF",
                ["AccentSoft"] = "#8FD0FF",
                ["AccentBright"] = "#3FA9FF",
                ["BadgeAdvance"] = "#7EE787",
                ["BadgeRewrite"] = "#FFD166",
                ["BadgeErase"] = "#FF6B6B",
                ["BadgeError"] = "#FF9B9B",
                ["BadgeText"] = "#05070C",
                ["Ref"] = "#F0C674",
                ["Sha"] = "#79C0FF",
                ["Info"] = "#8AB4FF",
                ["Keyword"] = "#C792EA",
                ["DiffAdded"] = "#7EE787",
                ["DiffRemoved"] = "#FF9B9B",
                ["DiffAddedBg"] = "#0E2A18",
                ["DiffRemovedBg"] = "#2A1212",
                ["DiffHunkBg"] = "#101A2B",
                ["DiffGutter"] = "#4E6A8C",
                ["Overlay"] = "#CC05070C",
                ["ConsentSurface"] = "#1A2438",
                ["RewriteBorder"] = "#8A6A20",
                ["EraseBorder"] = "#8A3030",
                ["LoadingTrack"] = "#14243D",
                ["LoadingSweep"] = "#3FA9FF",
                ["OnAccent"] = "#FFFFFF",
                ["StarMain"] = "#E8F4FF",
                ["Branch1"] = "#8FD0FF", ["Branch2"] = "#F0C674", ["Branch3"] = "#7EE787", ["Branch4"] = "#FF9B9B",
                ["Branch5"] = "#C792EA", ["Branch6"] = "#79C0FF", ["Branch7"] = "#FFA657", ["Branch8"] = "#56D364",
            }),
        ["shuang-bai"] = new(
            "shuang-bai",
            "霜白",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["AppBackground"] = "#F7FAFE",
                ["Surface"] = "#FFFFFF",
                ["SurfaceRaised"] = "#EEF4FA",
                ["SurfaceAlt"] = "#E8F0F8",
                ["SurfaceHover"] = "#E2EDF8",
                ["SurfaceRow"] = "#F0F6FC",
                ["SurfaceSelection"] = "#D8E8F8",
                ["Selection"] = "#D8E8F8",
                ["Border"] = "#D4E0EC",
                ["BorderStrong"] = "#89A9C4",
                ["TextPrimary"] = "#000000",
                ["TextMuted"] = "#4E6278",
                ["TextSubtle"] = "#6B7D90",
                ["Accent"] = "#DCEBFA",
                ["AccentHover"] = "#C7E0F5",
                ["AccentStrong"] = "#2F6FA8",
                ["AccentText"] = "#123A5A",
                ["AccentSoft"] = "#1F5F8A",
                ["AccentBright"] = "#2F80C0",
                ["BadgeAdvance"] = "#1F7A3A",
                ["BadgeRewrite"] = "#9A6A00",
                ["BadgeErase"] = "#B42318",
                ["BadgeError"] = "#B42318",
                ["BadgeText"] = "#FFFFFF",
                ["Ref"] = "#8A5A00",
                ["Sha"] = "#1F5FA8",
                ["Info"] = "#2563EB",
                ["Keyword"] = "#6B3FA0",
                ["DiffAdded"] = "#1F7A3A",
                ["DiffRemoved"] = "#B42318",
                ["DiffAddedBg"] = "#E6F6EC",
                ["DiffRemovedBg"] = "#FDECEC",
                ["DiffHunkBg"] = "#EEF3F8",
                ["DiffGutter"] = "#7A8FA5",
                ["Overlay"] = "#CCF7FAFE",
                ["ConsentSurface"] = "#EAF2FA",
                ["RewriteBorder"] = "#B48A2A",
                ["EraseBorder"] = "#C05050",
                ["LoadingTrack"] = "#DCE8F4",
                ["LoadingSweep"] = "#2F80C0",
                ["OnAccent"] = "#FFFFFF",
                ["StarMain"] = "#1F5FA8",
                ["Branch1"] = "#1F5FA8", ["Branch2"] = "#8A5A00", ["Branch3"] = "#1F7A3A", ["Branch4"] = "#B42318",
                ["Branch5"] = "#6B3FA0", ["Branch6"] = "#1F6B57", ["Branch7"] = "#A44A6E", ["Branch8"] = "#2F7A4A",
            }),
        ["ai-lv"] = new(
            "ai-lv",
            "艾绿",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["AppBackground"] = "#DCEBE2",
                ["Surface"] = "#F7FCF9",
                ["SurfaceRaised"] = "#C9E2D4",
                ["SurfaceAlt"] = "#C0DCCB",
                ["SurfaceHover"] = "#B6D6C4",
                ["SurfaceRow"] = "#D2E8DB",
                ["SurfaceSelection"] = "#B8DFC9",
                ["Selection"] = "#B8DFC9",
                ["Border"] = "#A8CCB9",
                ["BorderStrong"] = "#6FA98A",
                ["TextPrimary"] = "#000000",
                ["TextMuted"] = "#3D6651",
                ["TextSubtle"] = "#557D68",
                ["Accent"] = "#C8EAD8",
                ["AccentHover"] = "#B1DFC6",
                ["AccentStrong"] = "#2F7A50",
                ["AccentText"] = "#123A25",
                ["AccentSoft"] = "#1A5F40",
                ["AccentBright"] = "#258A5B",
                ["BadgeAdvance"] = "#1A6B3F",
                ["BadgeRewrite"] = "#B7791F",
                ["BadgeErase"] = "#991E14",
                ["BadgeError"] = "#991E14",
                ["BadgeText"] = "#FFFFFF",
                ["Ref"] = "#684E00",
                ["Sha"] = "#1A5B4A",
                ["Info"] = "#256850",
                ["Keyword"] = "#5B3F75",
                ["DiffAdded"] = "#0F5A32",
                ["DiffRemoved"] = "#991E14",
                ["DiffAddedBg"] = "#B5DCC4",
                ["DiffRemovedBg"] = "#F4DADA",
                ["DiffHunkBg"] = "#CDE6D9",
                ["DiffGutter"] = "#5E7A6B",
                ["Overlay"] = "#CCDCEBE2",
                ["ConsentSurface"] = "#C7E2D2",
                ["RewriteBorder"] = "#C08A2E",
                ["EraseBorder"] = "#C05050",
                ["LoadingTrack"] = "#B8D6C4",
                ["LoadingSweep"] = "#258A5B",
                ["OnAccent"] = "#FFFFFF",
                ["StarMain"] = "#1A5B4A",
                ["Branch1"] = "#1A5175", ["Branch2"] = "#755A00", ["Branch3"] = "#1A683F", ["Branch4"] = "#991E14",
                ["Branch5"] = "#5B3F75", ["Branch6"] = "#1A5B4A", ["Branch7"] = "#8B3F5E", ["Branch8"] = "#28683F",
            }),        ["tao-yao"] = new(
            "tao-yao",
            "桃夭",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["AppBackground"] = "#FFF8FA",
                ["Surface"] = "#FFFFFF",
                ["SurfaceRaised"] = "#FDEEF3",
                ["SurfaceAlt"] = "#FAE6ED",
                ["SurfaceHover"] = "#F8DCE6",
                ["SurfaceRow"] = "#FDF1F5",
                ["SurfaceSelection"] = "#F7DDE7",
                ["Selection"] = "#F7DDE7",
                ["Border"] = "#EBCBD7",
                ["BorderStrong"] = "#D79AB1",
                ["TextPrimary"] = "#000000",
                ["TextMuted"] = "#7A5564",
                ["TextSubtle"] = "#936E7D",
                ["Accent"] = "#FBE3EC",
                ["AccentHover"] = "#F6D2E0",
                ["AccentStrong"] = "#B85E80",
                ["AccentText"] = "#5A1F33",
                ["AccentSoft"] = "#9A3F5E",
                ["AccentBright"] = "#C95C86",
                ["BadgeAdvance"] = "#2F7A4A",
                ["BadgeRewrite"] = "#B7791F",
                ["BadgeErase"] = "#B42318",
                ["BadgeError"] = "#B42318",
                ["BadgeText"] = "#FFFFFF",
                ["Ref"] = "#8A5A00",
                ["Sha"] = "#8A3F68",
                ["Info"] = "#A44A6E",
                ["Keyword"] = "#7A3F8A",
                ["DiffAdded"] = "#2F7A4A",
                ["DiffRemoved"] = "#A8325A",
                ["DiffAddedBg"] = "#E8F6EC",
                ["DiffRemovedBg"] = "#F6D2DF",
                ["DiffHunkBg"] = "#F9EDF2",
                ["DiffGutter"] = "#9A7A86",
                ["Overlay"] = "#CCFFF8FA",
                ["ConsentSurface"] = "#FBEFF4",
                ["RewriteBorder"] = "#C08A2E",
                ["EraseBorder"] = "#C05050",
                ["LoadingTrack"] = "#F2DCE5",
                ["LoadingSweep"] = "#C95C86",
                ["OnAccent"] = "#FFFFFF",
                ["StarMain"] = "#8A3F68",
                ["Branch1"] = "#8A3F68", ["Branch2"] = "#8A5A00", ["Branch3"] = "#2F7A4A", ["Branch4"] = "#B42318",
                ["Branch5"] = "#7A3F8A", ["Branch6"] = "#1F6B57", ["Branch7"] = "#A44A6E", ["Branch8"] = "#2F7A4A",
            }),
    };

    private static readonly Dictionary<string, IBrush> Brushes = new(StringComparer.Ordinal);

    public static IReadOnlyList<ThemePalette> All { get; } =
        new[] { Palettes["dai-lan"], Palettes["shuang-bai"], Palettes["ai-lv"], Palettes["tao-yao"] };

    public static ThemePalette Current { get; private set; } = Palettes[DefaultKey];

    public static bool IsLight { get; private set; }

    public static event EventHandler? Changed;

    public static ThemePalette Apply(string? key)
    {
        if (string.IsNullOrWhiteSpace(key) || !Palettes.TryGetValue(key, out var palette))
        {
            palette = Palettes[DefaultKey];
        }

        Current = palette;
        Brushes.Clear();

        var app = Application.Current;
        var resources = app?.Resources;
        var background = Color.Parse(palette.Colors["AppBackground"]);
        var light = (0.299 * background.R) + (0.587 * background.G) + (0.114 * background.B) > 128;
        IsLight = light;
        if (app is not null)
        {
            app.RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark;
        }

        foreach (var (token, hex) in palette.Colors)
        {
            var brush = new SolidColorBrush(Color.Parse(hex));
            Brushes[token] = brush;
            if (resources is not null)
            {
                resources[token] = brush;
            }
        }

        Changed?.Invoke(null, EventArgs.Empty);
        return palette;
    }

    public static IBrush Brush(string token)
    {
        if (Brushes.Count == 0)
        {
            Apply(Current.Key);
        }

        return Brushes.TryGetValue(token, out var brush)
            ? brush
            : Brushes["TextPrimary"];
    }

    public static Color GetColor(string token)
    {
        var brush = Brush(token);
        return brush is SolidColorBrush solid ? solid.Color : Colors.Transparent;
    }
}
