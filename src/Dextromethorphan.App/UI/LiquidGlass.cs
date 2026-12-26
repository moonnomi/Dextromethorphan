using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Media3D;
using Dextromethorphan.Core.Models;

namespace Dextromethorphan.App.UI;

/// <summary>Everything a lens needs that depends on its size, theme or user preferences.</summary>
internal readonly record struct GlassOptics(Size Size, DpiScale Dpi, double Radius, Color Matte,
    double ContrastRange, double Strength, double TintDensity, Color Accent, double Magnification);

/// <summary>
/// The lens behind every live glass surface. A rounded bezel folds a sharp view of whatever is
/// beneath while the face stays quiet: blurred and contrast-guarded under the player's labels
/// (frosted), or a clear, slightly magnifying reading glass over the sidebar's own rows.
/// </summary>
internal sealed class LiquidGlassEffect : ShaderEffect
{
    private const double Bend = 50;         // DIPs folded inward at the contour, at 100% refraction
    private const double Dispersion = .07;
    private const double Saturation = 1.55;
    private const double Transmission = .60;
    private const double ClearBend = 13;    // a thin plate: letters shear at the rim, they do not vanish
    private const double ClearDispersion = .045;
    // The rail's ink is neutral, but its subpixel antialiasing is not; magnified at the rim it turns rainbow.
    private const double ClearSaturation = .25;

    private static readonly Lazy<PixelShader?> Hardware = new(() => Load(ShaderRenderMode.HardwareOnly));
    private static readonly Lazy<PixelShader?> Software = new(() => Load(ShaderRenderMode.SoftwareOnly));

    private static readonly DependencyProperty SharpProperty =
        RegisterPixelShaderSamplerProperty("Sharp", typeof(LiquidGlassEffect), 0, SamplingMode.Bilinear);
    private static readonly DependencyProperty SoftProperty =
        RegisterPixelShaderSamplerProperty("Soft", typeof(LiquidGlassEffect), 1, SamplingMode.Bilinear);
    private static readonly DependencyProperty BoxProperty = Constant("Box", 0);
    private static readonly DependencyProperty CoreProperty = Constant("Core", 1);
    private static readonly DependencyProperty BendProperty = Constant("Bend", 2);
    private static readonly DependencyProperty DyeProperty = Constant("Dye", 3);
    private static readonly DependencyProperty ToneProperty = Constant("Tone", 4);
    private static readonly DependencyProperty LightProperty = Constant("Light", 5);
    private static readonly DependencyProperty GuardProperty = Constant("Guard", 6);
    private static readonly DependencyProperty FaceProperty = Constant("Face", 7);
    private static DependencyProperty Constant(string name, int register) =>
        DependencyProperty.Register(name, typeof(Point4D), typeof(LiquidGlassEffect),
            new UIPropertyMetadata(new Point4D(), PixelShaderConstantCallback(register)));

    private readonly bool _frosted;

    private LiquidGlassEffect(PixelShader shader, Brush? soft)
    {
        PixelShader = shader;
        _frosted = soft is not null;
        SetValue(SoftProperty, soft ?? ImplicitInput);
        UpdateShaderValue(SharpProperty);
        UpdateShaderValue(SoftProperty);
        foreach (var constant in new[] { BoxProperty, CoreProperty, BendProperty, DyeProperty, ToneProperty, LightProperty, GuardProperty, FaceProperty })
            UpdateShaderValue(constant);
    }

    protected override Freezable CreateInstanceCore() => new LiquidGlassEffect(PixelShader, _frosted ? (Brush)GetValue(SoftProperty) : null);
    /// <param name="soft">The blurred view for a frosted face, or null for clear glass.</param>
    internal static LiquidGlassEffect? Create(bool software, Brush? soft) =>
        (software ? Software : Hardware).Value is { } shader ? new LiquidGlassEffect(shader, soft) : null;

    private static PixelShader? Load(ShaderRenderMode mode)
    {
        try
        {
            var shader = new PixelShader { ShaderRenderMode = mode };
            var resource = Application.GetResourceStream(new Uri("/Dextromethorphan;component/UI/LiquidGlass.ps", UriKind.Relative));
            if (resource is null) return null;
            using var bytecode = resource.Stream;
            shader.SetStreamSource(bytecode);
            shader.Freeze();
            return shader;
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    internal void SetOptics(in GlassOptics o)
    {
        double w = o.Size.Width, h = o.Size.Height, px = (o.Dpi.DpiScaleX + o.Dpi.DpiScaleY) * .5;
        var radius = Math.Clamp(o.Radius, 1, Math.Min(w, h) * .5);
        SetValue(BoxProperty, new Point4D(w, h, radius, px));
        // Bezel width equals the corner radius: contour and lens share one distance field,
        // so the bend turns the corner without a diagonal crease.
        SetValue(CoreProperty, new Point4D(w * .5 - radius, h * .5 - radius, 1 / radius, _frosted ? Saturation : ClearSaturation));
        // The implicit input may include a transparent device-pixel gutter at fractional DPI.
        double padX = 1.5 / (o.Dpi.DpiScaleX * w), padY = 1.5 / (o.Dpi.DpiScaleY * h);
        SetValue(GuardProperty, new Point4D(padX, padY, 1 - padX, 1 - padY));
        if (_frosted) SetFrosted(o, w, h, radius);
        else SetClear(o, w, h, radius);
    }

    // The sidebar is a known, bounded scene that already contains the row's own ink. Resolve it
    // directly: no low-pass halo and no dark text guard, only a breath of the accent.
    private void SetClear(in GlassOptics o, double w, double h, double radius)
    {
        var light = LightMatte(o.Matte);
        var (matte, accent) = (o.Matte, o.Accent);
        var bend = ClearBend * o.Strength * radius / 17;
        SetValue(BendProperty, new Point4D(bend / w, bend / h, ClearDispersion, 0));
        var dye = .025 + .265 * o.TintDensity;
        double Dye(byte m, byte a) => ((.30 * m + .70 * a) / 255d) * dye;
        SetValue(DyeProperty, new Point4D(Dye(matte.R, accent.R), Dye(matte.G, accent.G), Dye(matte.B, accent.B), 1 - dye));
        SetValue(ToneProperty, new Point4D(0, 4, 0, light ? .10 : .30));
        // A white streak vanishes on a light rail; there the lip reads as a soft shade instead.
        SetValue(LightProperty, new Point4D(-.50, -.866, .9 / w, light ? -.13 : .24));
        SetValue(FaceProperty, new Point4D(1, 1, light ? -.10 : .07, o.Magnification * Math.Min(1, o.Strength)));
    }

    private void SetFrosted(in GlassOptics o, double w, double h, double radius)
    {
        var matte = o.Matte;
        var bend = Bend * o.Strength * radius / 30;
        SetValue(BendProperty, new Point4D(bend / w, bend / h, Dispersion, 3));

        bool light = LightMatte(matte);
        double pole = light ? 1 : 0, sign = light ? -1 : 1;
        const double normal = AppSettings.DefaultGlassTint;
        double transmission = o.TintDensity <= normal
            ? Transmission + (.86 - Transmission) * (1 - o.TintDensity / normal)
            : Transmission + (.14 - Transmission) * ((o.TintDensity - normal) / (1 - normal));
        double t = o.ContrastRange < 0 ? 0 : transmission;
        double Base(byte c) => (c / 255d * (1 - t) - pole) * sign;
        double extreme = light ? 0 : t;
        double r = Base(matte.R) + extreme, g = Base(matte.G) + extreme, b = Base(matte.B) + extreme;
        // RMS darkness bounds weighted mean darkness on light glass; the sRGB transfer
        // is convex. On dark glass, map the ink limit into RMS so a saturated red or
        // blue need not be dimmed like a white cover.
        double maxExposure = Math.Sqrt(.2126 * r * r + .7152 * g * g + .0722 * b * b);
        double limit = o.ContrastRange < 0 ? 1 : light ? o.ContrastRange
            : SafeDarkRms(o.ContrastRange, Math.Max(r, Math.Max(g, b)));
        double tail = Math.Min(.09, limit / Math.Max(.00001, maxExposure));
        SetValue(DyeProperty, new Point4D(Base(matte.R), Base(matte.G), Base(matte.B), t * sign));
        SetValue(ToneProperty, new Point4D(pole, Math.Max(0, limit - tail * maxExposure), tail, light ? .30 : .42));
        SetValue(LightProperty, new Point4D(-.50, -.866, 1.4 / Math.Max(w, h), light ? .34 : .26));
        SetValue(FaceProperty, new Point4D(0, .62, .10, o.Magnification));
    }

    private static bool LightMatte(Color matte) => matte.R * .2126 + matte.G * .7152 + matte.B * .0722 > 150;

    // An upper envelope of the exact 8-bit WCAG transfer, f(x) <= a*x*x + b,
    // valid up to the brightest channel the uniform dye can output. Each
    // code is bounded from one LSB below to allow for compositor rounding.
    // Thus a * sum(w*x*x) + b also bounds the luminance of any color.
    private static readonly double[] SrgbLuminance = Enumerable.Range(0, 256).Select(i =>
        (ThemeManager.ContrastRatio(Colors.Black, Color.FromRgb((byte)i, (byte)i, (byte)i)) - 1) * .05).ToArray();
    private static double SafeDarkRms(double maxGray, double brightest)
    {
        int hi = Math.Clamp((int)Math.Ceiling(brightest * 255), 1, 255);
        double c = hi / 255d, a = Math.Max(.84, SrgbLuminance[hi] / (c * c)), b = 0;
        for (int i = 1; i <= hi; i++)
        {
            double min = (i - 1) / 255d;
            b = Math.Max(b, SrgbLuminance[i] - a * min * min);
        }
        return Math.Sqrt(Math.Max(0, (SrgbLuminance[(int)Math.Round(maxGray * 255)] - b) / a));
    }
}
