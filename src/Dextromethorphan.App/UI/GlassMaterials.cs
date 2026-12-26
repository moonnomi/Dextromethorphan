using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using Windows.UI.ViewManagement;

namespace Dextromethorphan.App.UI;

/// <summary>Theme-derived materials for the small control layer above the matte library.
/// The deterministic brush plate also stands alone when GPU optics are unavailable.</summary>
internal static class GlassMaterials
{
    private static readonly Lazy<UISettings?> WindowsEffects = new(() =>
    {
        try { return new UISettings(); }
        catch (Exception e) when (e is COMException or TypeLoadException or PlatformNotSupportedException) { return null; }
    });

    internal static UISettings? SystemSettings => WindowsEffects.Value;

    internal static bool EffectsEnabled
    {
        get
        {
            try { return SystemSettings?.AdvancedEffectsEnabled ?? false; }
            catch (Exception e) when (e is COMException or PlatformNotSupportedException) { return false; }
        }
    }

    // The transport and two small active-state accents can follow the album; field glass,
    // the matte browser and the user's saved accent do not track the cover.
    internal const string Plate = "PlayerGradient";
    internal const string Wash = "TransportReflectionBrush";
    internal const string Rim = "TransportRimBrush";
    internal const string Lens = "TransportLensBrush";
    internal const string Field = "FieldGlassBrush";
    internal const string FieldRim = "FieldGlassRimBrush";
    internal const string MaterialAccent = "MaterialAccentBrush";
    internal const string ActiveNav = "ActiveNavGlassBrush";
    internal const string OpticsProfile = "TransportOpticalProfile";

    internal static TransportOpticalProfile? CreateOpticsProfile(ThemePalette p, bool effects)
    {
        if (!effects) return null;
        var light = p.Theme == "Light";
        // The transparent lip is above the native controls. Below it, do not
        // mix arbitrary artwork pixels into the floor behind text and icons.
        return new(SafeDockColor(p, Mix(p.Surface, p.MaterialTint, light ? .038 : .067)),
            p.OpaqueBackground);
    }

    internal static Color MaterialAccentColor(ThemePalette p)
    {
        var album = p.MaterialTint != p.Accent;
        var requested = album ? Mix(p.Accent, p.MaterialTint, .62) : p.Accent;
        return ThemeManager.EnsureContrast(requested, p.SurfaceHover, 3.5).Adjusted;
    }

    private static Color SafeDockColor(ThemePalette p, Color color)
    {
        var materialAccent = MaterialAccentColor(p);
        for (var i = 0; i < 24 && (ThemeManager.ContrastRatio(p.TextMuted, color) < 4.6
            || ThemeManager.ContrastRatio(p.Text, color) < 4.6
            || ThemeManager.ContrastRatio(p.Accent, color) < 3.10
            || ThemeManager.ContrastRatio(materialAccent, color) < 3.10); i++)
            color = Mix(color, p.OpaqueBackground, .17);
        return color;
    }

    /// <summary>The brightest part of a field, tab or popup; outlines must stay visible against it.</summary>
    internal static Color FieldLipColor(ThemePalette p) =>
        SafeFieldColor(p, Mix(p.SurfaceRaised, Colors.White, p.Theme == "Light" ? .60 : .085));

    private static Color SafeFieldColor(ThemePalette p, Color color)
    {
        for (var i = 0; i < 24 && ThemeManager.ContrastRatio(p.TextMuted, color) < 4.6; i++)
            color = Mix(color, p.OpaqueBackground, .17);
        return color;
    }

    internal static Dictionary<string, Brush> Create(ThemePalette p, bool effects)
    {
        var set = Transport(p, effects);
        var light = p.Theme == "Light";
        // Tabs, the queue, menus and popups float over a flat matte: there is nothing behind them
        // to bend, so a live lens would cost GPU time and show nothing. They share the lens's
        // lighting instead: a lit upper lip, a quiet face and a faint return at the far edge.
        Color Face(Color color) => SafeFieldColor(p, color);
        set[Field] = effects ? Line(new(0,0), new(.18,1),
            (0, FieldLipColor(p)),
            (.16, Face(Mix(p.SurfaceRaised, Colors.White, light ? .30 : .025))),
            (.60, Face(Mix(p.SurfaceRaised, p.Surface, .45))),
            (1, Face(Mix(p.SurfaceRaised, Colors.White, light ? .20 : .03))))
            : new SolidColorBrush(p.SurfaceRaised);
        var glint = light ? Colors.Black : Colors.White;
        set[FieldRim] = effects ? Line(new(0,0), new(1,1),
            (0, Mix(p.Border, glint, light ? .10 : .46)), (.22, Mix(p.Border, glint, light ? .04 : .16)),
            (.52, Mix(p.Border, p.Surface, .35)), (.80, p.Border), (1, Mix(p.Border, glint, light ? .06 : .26)))
            : new SolidColorBrush(p.Border);
        return set;
    }

    internal static Dictionary<string, Brush> Transport(ThemePalette p, bool effects)
    {
        if (!effects) return new()
        {
            [Plate] = new SolidColorBrush(p.Surface), [Wash] = Brushes.Transparent,
            [Rim] = new SolidColorBrush(p.Border), [Lens] = new SolidColorBrush(p.Text),
            [MaterialAccent] = new SolidColorBrush(p.Accent), [ActiveNav] = new SolidColorBrush(p.SurfaceHover)
        };
        var light = p.Theme == "Light";
        var tint = p.MaterialTint;
        Color Body(Color color) => SafeDockColor(p, color);
        var top = Body(Mix(Mix(p.SurfaceRaised, p.Text, light ? .015 : .025), tint, light ? .060 : .110));
        var core = Body(Mix(p.SurfaceRaised, p.Surface, .60));
        var lower = Body(Mix(p.Surface, tint, light ? .035 : .055));
        var lip = Body(Mix(p.SurfaceRaised, tint, light ? .085 : .135));
        var reflection = Body(Mix(p.SurfaceRaised, tint, light ? .19 : .33));
        var radiance = new RadialGradientBrush
        {
            // Light enters at the upper leading edge above the sleeve, and falls away well
            // before the center buttons. The eased shoulder avoids an obvious disk silhouette.
            Center = new(.10, -.36), GradientOrigin = new(.10,-.36), RadiusX = .55, RadiusY = 2.62,
            ColorInterpolationMode = ColorInterpolationMode.SRgbLinearInterpolation
        };
        radiance.GradientStops.Add(new GradientStop(reflection, 0));
        radiance.GradientStops.Add(new GradientStop(Alpha(reflection, 154), .45));
        radiance.GradientStops.Add(new GradientStop(Alpha(reflection, 32), .81));
        radiance.GradientStops.Add(new GradientStop(Alpha(reflection, 0), 1));
        var rimPeak = Mix(Mix(p.Border, tint, .27), light ? Colors.Black : Colors.White, light ? .10 : .48);
        var rimReturn = Mix(p.Border, tint, light ? .26 : .37);
        var near = Mix(p.Text, tint, light ? .04 : .045);
        var far = Mix(p.Text, tint, light ? .155 : .22);
        return new()
        {
            [Plate] = Line(new(0,0), new(0,1), (0,top), (.34,core), (.79,lower), (1,lip)),
            [Wash] = radiance,
            [Rim] = Line(new(0,0), new(1,.76), (0,rimPeak), (.20,rimReturn),
                (.46,p.Border), (.71,Mix(p.Border,p.Surface,.49)), (1,rimReturn)),
            [Lens] = Line(new(.12,0),new(.86,1), (0,near), (.43,p.Text), (1,far)),
            [MaterialAccent] = new SolidColorBrush(MaterialAccentColor(p)),
            [ActiveNav] = Line(new(0,0), new(.47,1),
                (0, Body(Mix(p.SurfaceRaised, tint, light ? .12 : .19))),
                (.46, Body(Mix(p.SurfaceRaised, tint, light ? .08 : .12))),
                (1, Body(Mix(p.Surface, tint, light ? .08 : .11))))
        };
    }

    internal static Dictionary<string, Brush> HighContrast(HighContrastThemePalette p) => new()
    {
        [Plate] = new SolidColorBrush(p.Window), [Wash] = Brushes.Transparent,
        [Rim] = new SolidColorBrush(p.WindowText), [Lens] = new SolidColorBrush(p.WindowText),
        [Field] = new SolidColorBrush(p.Window), [FieldRim] = new SolidColorBrush(p.WindowText),
        [MaterialAccent] = new SolidColorBrush(p.Highlight), [ActiveNav] = new SolidColorBrush(p.Highlight)
    };

    internal static Dictionary<string, Brush> Freeze(Dictionary<string, Brush> brushes)
    {
        foreach (var brush in brushes.Values) if (!brush.IsFrozen) brush.Freeze();
        return brushes;
    }

    private static LinearGradientBrush Line(Point start, Point end, params (double Offset, Color Color)[] stops)
    {
        var brush = new LinearGradientBrush { StartPoint=start, EndPoint=end, ColorInterpolationMode=ColorInterpolationMode.SRgbLinearInterpolation };
        foreach (var stop in stops) brush.GradientStops.Add(new GradientStop(stop.Color, stop.Offset));
        return brush;
    }
    private static Color Alpha(Color c, byte a) => Color.FromArgb(a,c.R,c.G,c.B);
    private static Color Mix(Color a, Color b, double t)
    {
        static byte Channel(byte x, byte y, double t) => (byte)Math.Round(x + (y-x)*t);
        return Color.FromRgb(Channel(a.R,b.R,t),Channel(a.G,b.G,t),Channel(a.B,b.B,t));
    }
}
