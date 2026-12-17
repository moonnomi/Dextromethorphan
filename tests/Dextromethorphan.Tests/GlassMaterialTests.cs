using System.Windows.Media;
using System.Windows.Threading;
using Dextromethorphan.App.UI;

namespace Dextromethorphan.Tests;

[Collection(WpfTestCollection.Name)]
public sealed class GlassMaterialTests
{
    [Theory]
    [InlineData("Dark")]
    [InlineData("Light")]
    [InlineData("Amoled")]
    public void EveryTintKeepsTheMatteBaseAndTheUsersAccent(string theme)
    {
        var config = new ThemeConfiguration(theme, "#25B5A9", "Segoe UI", 14);
        var baseline = ThemeManager.CreatePalette(config);
        foreach (var art in new[] { "#FF0080", "#00FF00", "#FFFFFF", "#000000", "#777777" })
        {
            var next = ThemeManager.CreatePalette(config with { AmbienceColor = art });
            Assert.Equal(baseline, next with { MaterialTint = baseline.MaterialTint });
            Assert.Equal(art, ThemeManager.ToHex(next.MaterialTint));
        }
        Assert.Equal(baseline.Accent, baseline.MaterialTint);
    }

    [Theory]
    [InlineData("Dark")]
    [InlineData("Light")]
    [InlineData("Amoled")]
    public void TheOpticalBodyKeepsTextGlyphsAndSliderLegibleEvenWithExtremeSleeves(string theme)
    {
        foreach (var art in new[] { "#FFFF00", "#FF0000", "#FFFFFF", "#000000", "#00FF00", "#0010FF" })
        foreach (var accent in new[] { "#242424", "#8290FF", "#EAEAEA" })
        {
            var p = ThemeManager.CreatePalette(new ThemeConfiguration(theme, accent, "Segoe UI", 14, AmbienceColor: art));
            var glass = GlassMaterials.Create(p, true);
            var plate = Assert.IsType<LinearGradientBrush>(glass[GlassMaterials.Plate]);
            var wash = Assert.IsType<RadialGradientBrush>(glass[GlassMaterials.Wash]).GradientStops[0].Color;
            for (var i = 1; i < plate.GradientStops.Count; ++i)
            for (var x = 0; x <= 8; ++x)
            for (var a = 0; a <= 8; ++a)
            {
                var beneath = Mix(plate.GradientStops[i-1].Color, plate.GradientStops[i].Color, x/8d);
                var bg = Mix(beneath, wash, a/8d);
                Assert.True(ThemeManager.ContrastRatio(p.TextMuted, bg) >= 4.5, $"{theme}/{art} small text");
                Assert.True(ThemeManager.ContrastRatio(p.Text, bg) >= 4.5, $"{theme}/{art} title");
                Assert.True(ThemeManager.ContrastRatio(p.Accent, bg) >= 3, $"{theme}/{art} slider");
            }
            foreach (var stop in Assert.IsType<LinearGradientBrush>(glass[GlassMaterials.Lens]).GradientStops)
                Assert.True(ThemeManager.ContrastRatio(p.OpaqueBackground, stop.Color) >= 4.5);
            foreach (var stop in Assert.IsType<LinearGradientBrush>(glass[GlassMaterials.Field]).GradientStops)
                Assert.True(ThemeManager.ContrastRatio(p.TextMuted, stop.Color) >= 4.5);
        }
    }

    [Fact]
    public void ReducedTransparencyAndSystemContrastUseSolidSurfaces()
    {
        var p = ThemeManager.CreatePalette("Dark", "#8290FF");
        var reduced = GlassMaterials.Create(p, false);
        Assert.All(reduced.Values, brush => Assert.IsType<SolidColorBrush>(brush));
        Assert.Equal(p.Surface, ((SolidColorBrush)reduced[GlassMaterials.Plate]).Color);
        Assert.Equal(0, ((SolidColorBrush)reduced[GlassMaterials.Wash]).Color.A);
        var system = new HighContrastThemePalette(Colors.Navy, Colors.Yellow, Colors.Blue, Colors.White, Colors.Gainsboro);
        var hc = GlassMaterials.HighContrast(system);
        Assert.All(hc.Values, brush => Assert.IsType<SolidColorBrush>(brush));
        Assert.Equal(system.Window, ((SolidColorBrush)hc[GlassMaterials.Plate]).Color);
        Assert.Equal(system.WindowText, ((SolidColorBrush)hc[GlassMaterials.Lens]).Color);
        Assert.Equal(0, ((SolidColorBrush)hc[GlassMaterials.Wash]).Color.A);
    }

    [Fact]
    public void TurningWindowsTransparencyOffOrOnRefreshesTheMaterialOnce()
    {
        var effects = true;
        var refreshed = 0;
        using var coordinator = new HighContrastThemeCoordinator(Dispatcher.CurrentDispatcher,
            () => false, () => throw new InvalidOperationException(), () => refreshed++,
            effectsEnabled: () => effects);
        coordinator.Start();
        coordinator.RefreshNow();
        effects = false;
        coordinator.RefreshNow();
        coordinator.RefreshNow();
        effects = true;
        coordinator.RefreshNow();
        Assert.Equal(2, refreshed);
    }

    private static Color Mix(Color a, Color b, double t)
    {
        static byte Lerp(byte x, byte y, double t) => (byte)Math.Round(x + (y-x)*t);
        return Color.FromRgb(Lerp(a.R,b.R,t),Lerp(a.G,b.G,t),Lerp(a.B,b.B,t));
    }
}
