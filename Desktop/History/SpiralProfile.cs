using System;

namespace GitOrbita.Desktop.History;

public enum SpiralKind
{
    Logarithmic,
    LogarithmicIndex,
    Archimedean,
    Fermat,
}

/// <summary>
/// Radius profiles used by the star map. All profiles share the same
/// pitch-angle parameter; only the radial growth differs.
/// </summary>
public static class SpiralProfile
{
    public static SpiralKind Parse(string? mode) =>
        mode?.Trim().ToLowerInvariant() switch
        {
            "index" => SpiralKind.LogarithmicIndex,
            "archimedean" or "equal-speed" or "linear" => SpiralKind.Archimedean,
            "fermat" => SpiralKind.Fermat,
            _ => SpiralKind.Logarithmic,
        };

    public static double RadiusAt(
        SpiralKind kind,
        int n,
        int count,
        double step,
        double radiusMin,
        double radiusMax)
    {
        if (count <= 1)
        {
            return radiusMin;
        }

        switch (kind)
        {
            case SpiralKind.Logarithmic:
            {
                var b = step > 1e-9
                    ? Math.Log(radiusMax / radiusMin) / ((count - 1) * step)
                    : 0.02;
                b = Math.Clamp(b, 0.01, 0.60);
                return radiusMin * Math.Exp(b * n * step);
            }

            case SpiralKind.LogarithmicIndex:
            {
                var b = Math.Log(radiusMax / radiusMin) / (count - 1);
                b = Math.Clamp(b, 0.0005, 0.20);
                return radiusMin * Math.Exp(b * n);
            }

            case SpiralKind.Archimedean:
            {
                var u = n / (double)(count - 1);
                return radiusMin + ((radiusMax - radiusMin) * u);
            }

            case SpiralKind.Fermat:
            {
                var u = Math.Max(0.0, n / (double)(count - 1));
                return radiusMin + ((radiusMax - radiusMin) * Math.Sqrt(u));
            }

            default:
                return radiusMin;
        }
    }
}
