using System;
using GitOrbita.Desktop.History;
using NUnit.Framework;

namespace GitOrbita.Desktop.Tests;

[TestFixture]
public sealed class SpiralProfileTests
{
    [Test]
    public void ArchimedeanUsesLinearRadius()
    {
        Assert.That(
            SpiralProfile.RadiusAt(SpiralKind.Archimedean, 0, 5, Math.PI / 4, 0.1, 0.9),
            Is.EqualTo(0.1).Within(1e-12));
        Assert.That(
            SpiralProfile.RadiusAt(SpiralKind.Archimedean, 2, 5, Math.PI / 4, 0.1, 0.9),
            Is.EqualTo(0.5).Within(1e-12));
        Assert.That(
            SpiralProfile.RadiusAt(SpiralKind.Archimedean, 4, 5, Math.PI / 4, 0.1, 0.9),
            Is.EqualTo(0.9).Within(1e-12));
    }

    [Test]
    public void FermatUsesSquareRootRadius()
    {
        Assert.That(
            SpiralProfile.RadiusAt(SpiralKind.Fermat, 0, 5, Math.PI / 4, 0.1, 0.9),
            Is.EqualTo(0.1).Within(1e-12));
        Assert.That(
            SpiralProfile.RadiusAt(SpiralKind.Fermat, 2, 5, Math.PI / 4, 0.1, 0.9),
            Is.EqualTo(0.1 + (0.8 * Math.Sqrt(0.5))).Within(1e-12));
        Assert.That(
            SpiralProfile.RadiusAt(SpiralKind.Fermat, 4, 5, Math.PI / 4, 0.1, 0.9),
            Is.EqualTo(0.9).Within(1e-12));
    }

    [Test]
    public void SpiralModeAliasesAreParsed()
    {
        Assert.That(SpiralProfile.Parse("angle"), Is.EqualTo(SpiralKind.Logarithmic));
        Assert.That(SpiralProfile.Parse("index"), Is.EqualTo(SpiralKind.LogarithmicIndex));
        Assert.That(SpiralProfile.Parse("archimedean"), Is.EqualTo(SpiralKind.Archimedean));
        Assert.That(SpiralProfile.Parse("equal-speed"), Is.EqualTo(SpiralKind.Archimedean));
        Assert.That(SpiralProfile.Parse("fermat"), Is.EqualTo(SpiralKind.Fermat));
        Assert.That(SpiralProfile.Parse("unknown"), Is.EqualTo(SpiralKind.Logarithmic));
    }
}
