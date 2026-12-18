using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using Dextromethorphan.Core.Models;

namespace Dextromethorphan.App.UI;

/// <summary>Theme-safe body tint and the base behind otherwise transparent sibling content.</summary>
public sealed record TransportOpticalProfile(Color Matte, Color Viewport);

/// <summary>
/// A native lens behind (never around) the controls. Its input is a retained
/// crop of a sibling in this window. WPF propagates artwork, scrolling and transitions directly;
/// there is no screenshot, settle timer, polling, per-frame application callback or texture history.
/// </summary>
public sealed class TransportOptics : FrameworkElement
{
    public static readonly DependencyProperty ProfileProperty = DependencyProperty.Register(
        nameof(Profile), typeof(TransportOpticalProfile), typeof(TransportOptics),
        new PropertyMetadata(null, (d, _) => ((TransportOptics)d).RefreshPolicy()));
    public static readonly DependencyProperty BackdropSourceProperty = DependencyProperty.Register(
        nameof(BackdropSource), typeof(FrameworkElement), typeof(TransportOptics),
        new PropertyMetadata(null, (d, _) => ((TransportOptics)d).RefreshPolicy()));
    public static readonly DependencyProperty BackdropViewportProperty = DependencyProperty.Register(
        nameof(BackdropViewport), typeof(FrameworkElement), typeof(TransportOptics),
        new PropertyMetadata(null, (d, _) => ((TransportOptics)d).RefreshPolicy()));
    public static readonly DependencyProperty CornerRadiusProperty = DependencyProperty.Register(
        nameof(CornerRadius), typeof(double), typeof(TransportOptics),
        new PropertyMetadata(19d, (d, _) => ((TransportOptics)d).ConfigureShader()),
        static v => (double)v >= 0 && double.IsFinite((double)v));
    public static readonly DependencyProperty RefractionStrengthProperty = DependencyProperty.Register(
        nameof(RefractionStrength), typeof(double), typeof(TransportOptics),
        new PropertyMetadata(AppSettings.DefaultGlassRefraction, OnTuningChanged),
        static v => double.IsFinite((double)v) && (double)v is >= 0 and <= 2.5);
    public static readonly DependencyProperty TintDensityProperty = DependencyProperty.Register(
        nameof(TintDensity), typeof(double), typeof(TransportOptics),
        new PropertyMetadata(AppSettings.DefaultGlassTint, OnTuningChanged),
        static v => double.IsFinite((double)v) && (double)v is >= 0 and <= 1);
    public static readonly DependencyProperty NavigationLensProperty = DependencyProperty.Register(
        nameof(NavigationLens), typeof(bool), typeof(TransportOptics), new PropertyMetadata(false, OnTuningChanged));
    private static void OnTuningChanged(DependencyObject d, DependencyPropertyChangedEventArgs _) => ((TransportOptics)d).ConfigureShader();
    private static readonly DependencyPropertyKey IsActivePropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(IsActive), typeof(bool), typeof(TransportOptics), new PropertyMetadata(false));
    public static readonly DependencyProperty IsActiveProperty = IsActivePropertyKey.DependencyProperty;

    private OpticalEffect? _lens;
    private DrawingBrush? _liveBrush;
    private FrameworkElement? _registeredSource;
    private TransportOpticalProfile? _registeredProfile;
    private TransportBackdropPlan? _registration;
    private Window? _window;
    private DpiScale _dpi;
    private bool _watchingLayout;
    private bool _softwareForTesting;
    private int _tuning = 1;
    private double _contrastRange;

    public TransportOptics()
    {
        Focusable = false;
        IsHitTestVisible = false;
        Loaded += (_, _) =>
        {
            RenderCapability.TierChanged += OnTierChanged;
            _window = Window.GetWindow(this);
            if (_window is not null) _window.StateChanged += OnWindowStateChanged;
            RefreshPolicy();
        };
        Unloaded += (_, _) =>
        {
            RenderCapability.TierChanged -= OnTierChanged;
            if (_window is not null) _window.StateChanged -= OnWindowStateChanged;
            _window = null;
            StopTracking();
        };
        IsEnabledChanged += (_, _) => RefreshPolicy();
        IsVisibleChanged += (_, _) => RefreshPolicy();
    }

    public TransportOpticalProfile? Profile
    {
        get => (TransportOpticalProfile?)GetValue(ProfileProperty);
        set => SetValue(ProfileProperty, value);
    }
    public FrameworkElement? BackdropSource
    {
        get => (FrameworkElement?)GetValue(BackdropSourceProperty);
        set => SetValue(BackdropSourceProperty, value);
    }
    public FrameworkElement? BackdropViewport
    {
        get => (FrameworkElement?)GetValue(BackdropViewportProperty);
        set => SetValue(BackdropViewportProperty, value);
    }
    public double CornerRadius
    {
        get => (double)GetValue(CornerRadiusProperty);
        set => SetValue(CornerRadiusProperty, value);
    }
    public double RefractionStrength
    {
        get => (double)GetValue(RefractionStrengthProperty);
        set => SetValue(RefractionStrengthProperty, value);
    }
    public double TintDensity
    {
        get => (double)GetValue(TintDensityProperty);
        set => SetValue(TintDensityProperty, value);
    }
    public bool NavigationLens
    {
        get => (bool)GetValue(NavigationLensProperty);
        set => SetValue(NavigationLensProperty, value);
    }
    public bool IsActive => (bool)GetValue(IsActiveProperty);
    internal bool HasBackdrop => _liveBrush is not null;
    internal int RegistrationCount { get; private set; }

    internal static bool CanUseHardware(int tier, bool supportsShader, bool softwareRendering) =>
        tier >= 2 && supportsShader && !softwareRendering;

    // Test seams only. Shipping on a software surface uses the normal native matte control.
    internal void SetSoftwareRenderForTesting(bool enabled)
    {
        if (_softwareForTesting == enabled) return;
        _softwareForTesting = enabled;
        StopTracking();
        RefreshPolicy();
    }
    internal void SetRefractionStrengthForTesting(double strength)
    {
        if (!double.IsFinite(strength) || strength < 0 || strength > 2.5)
            throw new ArgumentOutOfRangeException(nameof(strength));
        SetCurrentValue(RefractionStrengthProperty, strength);
    }
    internal void SetTuningForTesting(int preset)
    {
        if ((uint)preset >= Tunings.Length) throw new ArgumentOutOfRangeException(nameof(preset));
        _tuning = preset;
        ConfigureShader();
    }
    // Older WPF comparison fixtures request a synchronous refresh using this name.
    // This reconciles only geometry (not a raster capture).
    internal void CaptureNowForTesting() => RefreshPolicy();

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        RefreshPolicy();
    }
    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        RefreshPolicy();
    }
    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (_liveBrush is not null && IsActive)
            dc.DrawRectangle(_liveBrush, null, new Rect(RenderSize));
    }
    private void OnWindowStateChanged(object? sender, EventArgs args) => RefreshPolicy();
    private void OnTierChanged(object? sender, EventArgs args)
    {
        if (Dispatcher.CheckAccess()) RefreshPolicy();
        else _ = Dispatcher.InvokeAsync(RefreshPolicy);
    }

    // The rail may query this while its moving proxy is still collapsed. That
    // keeps the real native selection visible if no optical surface can run.
    internal bool MayRefract
    {
        get
        {
            if (!IsEnabled || Profile is null) return false;
            var target = PresentationSource.FromVisual(this)?.CompositionTarget as HwndTarget;
            return _softwareForTesting || CanUseHardware(RenderCapability.Tier >> 16,
                RenderCapability.IsPixelShaderVersionSupported(2, 0), RenderOptions.ProcessRenderMode == RenderMode.SoftwareOnly
                                                                     || target?.RenderMode == RenderMode.SoftwareOnly);
        }
    }

    private void RefreshPolicy()
    {
        var size = RenderSize;
        var dpi = VisualTreeHelper.GetDpi(this);
        if (!IsLoaded || !IsVisible || !IsEnabled || Profile is null || BackdropSource is null
            || _window?.WindowState == WindowState.Minimized || size.Width < 34 || size.Height < 34
            || size.Width * dpi.DpiScaleX * size.Height * dpi.DpiScaleY > 800_000)
        {
            StopTracking();
            return;
        }
        if (!MayRefract)
        {
            StopTracking();
            return;
        }
        _lens ??= OpticalEffect.Create(_softwareForTesting, NavigationLens);
        if (_lens is null)
        {
            StopTracking();
            return;
        }

        // LayoutUpdated is notification of a completed layout pass, not a frame clock.
        // Content redraws need no application callback. Even when other controls relayout,
        // an unchanged physical crop keeps its same brush.
        if (!_watchingLayout)
        {
            LayoutUpdated += OnLayoutUpdated;
            _watchingLayout = true;
        }
        Reconcile(dpi);
    }

    private void OnLayoutUpdated(object? sender, EventArgs args) => RefreshBackdropPosition();

    // Render-only motion (the dragged navigation pill) need not schedule a layout
    // pass. Its input handler can reconcile the crop explicitly, also when motion ends.
    internal void RefreshBackdropPosition()
    {
        if (_watchingLayout) Reconcile(VisualTreeHelper.GetDpi(this));
    }

    private void Reconcile(DpiScale dpi)
    {
        if (_lens is null || Profile is not { } profile || BackdropSource is not { } source ||
            TransportBackdrop.TryGetPlan(this, source, BackdropViewport) is not { } plan)
        {
            ClearRegistration();
            return;
        }
        if (ReferenceEquals(source, _registeredSource) && ReferenceEquals(profile, _registeredProfile)
            && _registration == plan && _dpi.Equals(dpi))
            return;
        if (!ReferenceEquals(profile, _registeredProfile))
            _contrastRange = ContrastRange(profile.Matte);
        bool shaderSizeOrColorChanged = _registration?.Lens != plan.Lens || !_dpi.Equals(dpi)
            || !ReferenceEquals(profile, _registeredProfile);
        _registeredProfile = profile;
        _registeredSource = source;
        _registration = plan;
        _dpi = dpi;
        _liveBrush = TransportBackdrop.CreateBrush(source, plan, profile);
        RegistrationCount++;
        if (shaderSizeOrColorChanged) ConfigureShader();
        if (!IsActive)
        {
            Effect = _lens;
            SetValue(IsActivePropertyKey, true);
        }
        InvalidateVisual();
    }

    private void ConfigureShader()
    {
        if (_lens is null || _registeredProfile is not { } profile || _registration is not { } plan) return;
        var accent = TryFindResource(GlassMaterials.MaterialAccent) is SolidColorBrush ink ? ink.Color : profile.Matte;
        _lens.SetOptics(plan.Lens, _dpi, CornerRadius, profile.Matte, _contrastRange, Tunings[_tuning],
            RefractionStrength, TintDensity, NavigationLens, accent);
    }
    private void ClearRegistration()
    {
        _registration = null;
        _liveBrush = null;
        _registeredProfile = null;
        _registeredSource = null;
        if (!IsActive) return;
        Effect = null;
        SetValue(IsActivePropertyKey, false);
        InvalidateVisual();
    }
    private void StopTracking()
    {
        if (_watchingLayout)
        {
            LayoutUpdated -= OnLayoutUpdated;
            _watchingLayout = false;
        }
        ClearRegistration();
        _lens = null;
    }

    // Maximum safe brightness (dark) or darkness (light), measured from the safe
    // black/white endpoint. Calculated once on palette change, never on pointer motion.
    private double ContrastRange(Color matte)
    {
        var light = LightMatte(matte);
        var foregrounds = new List<(Color Ink, double Ratio)>();
        foreach (var (name, ratio) in InkKeys)
            if (TryFindResource(name) is SolidColorBrush ink)
                foregrounds.Add((ink.Color, Math.Min(ratio, ThemeManager.ContrastRatio(ink.Color, matte))));
        var black = Colors.Black;
        var matteL = ThemeManager.ContrastRatio(black, matte);
        if (foregrounds.Exists(x => (ThemeManager.ContrastRatio(black, x.Ink) > matteL) == light))
            return -1; // Mixed foreground polarities: preserve the known-safe theme matte.
        int low = 0, high = 256;
        while (high - low > 1)
        {
            int step = (low + high) / 2;
            byte c = (byte)(light ? 255 - step : step);
            var end = Color.FromRgb(c, c, c);
            var endL = ThemeManager.ContrastRatio(black, end);
            if (foregrounds.TrueForAll(x => (ThemeManager.ContrastRatio(black, x.Ink) > endL) != light
                && ThemeManager.ContrastRatio(x.Ink, end) >= x.Ratio)) low = step;
            else high = step;
        }
        return low / 255d;
    }

    private static bool LightMatte(Color matte) => matte.R * .2126 + matte.G * .7152 + matte.B * .0722 > 150;
    // Small text remains above 4.5:1 after color quantization. Do not require
    // more than a custom theme already provides on its unmodified surface.
    private static readonly (string, double)[] InkKeys =
        [("TextBrush", 4.64), ("TextMutedBrush", 4.64), ("AccentBrush", 3.10), ("MaterialAccentBrush", 3.10)];

    private readonly record struct Tuning(double Bend, double BlurDip, double Transmission, double Dispersion, double Glint);
    private static readonly Tuning[] Tunings =
    [
        new(.80, 2.3, .40, .043, .42), // Clear
        new(1.0, 3.8, .37, .079, .54), // Floating Glass
        new(.86, 5.3, .22, .050, .46)  // Smoked
    ];

    private sealed class OpticalEffect : ShaderEffect
    {
        private static readonly Lazy<PixelShader?> Hardware = new(() => Load(ShaderRenderMode.HardwareOnly));
        private static readonly Lazy<PixelShader?> Software = new(() => Load(ShaderRenderMode.SoftwareOnly));
        private static readonly Lazy<ImageBrush> Field = new(() => SlabField.Create(false));
        private static readonly Lazy<ImageBrush> RailField = new(() => SlabField.Create(true));
        private bool _navigationField;
        private static readonly DependencyProperty InputProperty =
            RegisterPixelShaderSamplerProperty("Input", typeof(OpticalEffect), 0, SamplingMode.Bilinear);
        private static readonly DependencyProperty FieldProperty =
            RegisterPixelShaderSamplerProperty("Slab", typeof(OpticalEffect), 1, SamplingMode.Bilinear);
        private static readonly DependencyProperty GeometryProperty = Constant("Geometry", 0);
        private static readonly DependencyProperty RayProperty = Constant("Ray", 1);
        private static readonly DependencyProperty FloorProperty = Constant("Floor", 2);
        private static readonly DependencyProperty FinishProperty = Constant("Finish", 3);
        private static readonly DependencyProperty FrostProperty = Constant("Frost", 4);
        private static readonly DependencyProperty GuardProperty = Constant("Guard", 5);
        private static DependencyProperty Constant(string name, int register) =>
            DependencyProperty.Register(name, typeof(Point4D), typeof(OpticalEffect),
                new UIPropertyMetadata(new Point4D(), PixelShaderConstantCallback(register)));

        private OpticalEffect(PixelShader shader, bool navigation)
        {
            PixelShader = shader;
            _navigationField = navigation;
            SetValue(FieldProperty, (navigation ? RailField : Field).Value);
            UpdateShaderValue(InputProperty);
            UpdateShaderValue(FieldProperty);
            UpdateShaderValue(GeometryProperty);
            UpdateShaderValue(RayProperty);
            UpdateShaderValue(FloorProperty);
            UpdateShaderValue(FinishProperty);
            UpdateShaderValue(FrostProperty);
            UpdateShaderValue(GuardProperty);
        }
        protected override Freezable CreateInstanceCore() => new OpticalEffect(PixelShader, _navigationField);
        internal static OpticalEffect? Create(bool software, bool navigation) =>
            (software ? Software : Hardware).Value is { } shader ? new OpticalEffect(shader, navigation) : null;

        private static PixelShader? Load(ShaderRenderMode mode)
        {
            try
            {
                var shader = new PixelShader { ShaderRenderMode = mode };
                var resource = Application.GetResourceStream(
                    new Uri("/Dextromethorphan;component/UI/TransportOptics.ps", UriKind.Relative));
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

        internal void SetOptics(Size size, DpiScale dpi, double radius, Color matte,
            double contrastRange, Tuning tuning, double strength, double tintDensity, bool navigation, Color accent)
        {
            if (_navigationField != navigation)
            {
                _navigationField = navigation;
                SetValue(FieldProperty, (navigation ? RailField : Field).Value);
            }
            var w = size.Width;
            var h = size.Height;
            var scale = Math.Min(w / SlabField.Width, h / SlabField.Height);
            var gain = (SlabField.Range / 127d) * scale * tuning.Bend * strength;
            SetValue(GeometryProperty, new Point4D(w * .5, h * .5, Math.Clamp(radius, .6, Math.Min(w, h) * .5),
                (dpi.DpiScaleX + dpi.DpiScaleY) * .5));
            SetValue(RayProperty, new Point4D(gain / w, gain / h, 2 / (SlabField.Width * scale), .24));
            if (navigation)
            {
                // A registered crop of a known, bounded rail (not an arbitrary white album
                // cover). The moving plate includes the real row ink. Resolve it directly:
                // no low-pass halo, no separated RGB glyph, no dark transport text guard.
                // Full-strength polychromatic artwork still uses the protected path below.
                var dye = .025 + .265 * tintDensity;
                double Dye(byte m, byte a) => ((.30 * m + .70 * a) / 255d) * dye;
                SetValue(FloorProperty, new Point4D(Dye(matte.R, accent.R), Dye(matte.G, accent.G), Dye(matte.B, accent.B), 1 - dye));
                SetValue(FinishProperty, new Point4D(0, 0, .40, LightMatte(matte) ? .34 : .86));
                SetValue(FrostProperty, new Point4D(0, 0, 0, 1));
                double hx = .75 / (dpi.DpiScaleX * w), hy = .75 / (dpi.DpiScaleY * h);
                SetValue(GuardProperty, new Point4D(hx, hy, 1 - hx, 1 - hy));
                return;
            }
            // One dye density, including the lip. The rolloff only depends on sampled
            // brightness, not where the pixel lies on the lens. Its tail preserves
            // real differences between highlights/shadows instead of clipping to gray.
            bool light = LightMatte(matte);
            double pole = light ? 1 : 0, sign = light ? -1 : 1;
            const double normal = AppSettings.DefaultGlassTint;
            // Default exactly preserves the original dock calibration. The same bounded
            // contrast calculation below applies at both extremes of the density slider.
            double transmission = tintDensity <= normal
                ? tuning.Transmission + (.78 - tuning.Transmission) * (1 - tintDensity / normal)
                : tuning.Transmission + (.12 - tuning.Transmission) * ((tintDensity - normal) / (1 - normal));
            double t = contrastRange < 0 ? 0 : transmission;
            double Base(byte c) => (c / 255d * (1 - t) - pole) * sign;
            double extreme = light ? 0 : t;
            double r = Base(matte.R) + extreme, g = Base(matte.G) + extreme, b = Base(matte.B) + extreme;
            // RMS darkness bounds weighted mean darkness on light glass; the
            // sRGB transfer is convex. On dark glass, map the ink limit into RMS
            // so a saturated red or blue need not be dimmed like a white cover.
            double maxExposure = Math.Sqrt(.2126 * r * r + .7152 * g * g + .0722 * b * b);
            double limit = contrastRange < 0 ? 1 : light ? contrastRange
                : SafeDarkRms(contrastRange, Math.Max(r, Math.Max(g, b)));
            double tail = Math.Min(.09, limit / Math.Max(.00001, maxExposure));
            SetValue(FloorProperty, new Point4D(Base(matte.R), Base(matte.G), Base(matte.B), t * sign));
            SetValue(FinishProperty, new Point4D(pole, tuning.Dispersion, tuning.Glint * .70, light ? .36 : .82));
            SetValue(FrostProperty, new Point4D(tuning.BlurDip / w, tuning.BlurDip / h, Math.Max(0, limit - tail * maxExposure), tail));
            // The implicit input may include a transparent device-pixel gutter at fractional
            // DPI. Even its outermost bilinear blur taps must hit the actual opaque sibling.
            double padX = (tuning.BlurDip + 1.5 / dpi.DpiScaleX) / w;
            double padY = (tuning.BlurDip + 1.5 / dpi.DpiScaleY) / h;
            SetValue(GuardProperty, new Point4D(padX, padY, 1 - padX, 1 - padY));
        }
    }

    /// <summary>
    /// Geometry, not artwork. Each immutable ~207 KiB field evaluates the appropriate slab's
    /// continuous ray equations once per process, so both hardware and the WPF test rasterizer
    /// run exactly the same ps_2_0 fragment shader. It is independent of the window, album,
    /// theme, controls, scrolling and time. No window or video pixels ever enter this map.
    /// </summary>
    private static class SlabField
    {
        internal const int Width = 296, Height = 179, Range = 96;

        internal static ImageBrush Create(bool navigation)
        {
            static double Smooth(double a, double b, double x)
            {
                double t = Math.Clamp((x - a) / (b - a), 0, 1);
                return t * t * (3 - 2 * t);
            }
            static double Square(double x) => x * x;
            static byte Offset(double x) => (byte)Math.Clamp(Math.Round(128 + 127d * x / Range), 0, 255);
            const double hx = Width / 2d, hy = Height / 2d;
            var pixels = new byte[Width * Height * 4];
            for (var y = 0; y < Height; y++)
            {
                double py = y + .5 - hy, ny = py / hy, top = hy + py, bottom = hy - py;
                double t = Math.Exp(-Math.Pow(top / 18.3, 1.70)); // long top bevel
                for (var x = 0; x < Width; x++)
                {
                    double px = x + .5 - hx, nx = px / hx, side = hx - Math.Abs(px);
                    double s = Math.Exp(-side / (15 + 4.2 * Smooth(-.6, .5, nx)));
                    double left = Smooth(.12, .72, -nx);
                    double bd = bottom + .7 * left;
                    // The lower edge rolls under sharply. A side ray also crosses the
                    // vertical axis, as in a tilted piece of cut glass, not a fisheye.
                    double b = .10 * Math.Exp(-bd / 19) + .935 / (1 + Math.Exp(Math.Min(30, (bd - 7.2) / 2.5)));
                    double sidePower = 32 + 45 * Smooth(-.85, .35, ny);
                    sidePower += (40 - sidePower) * Smooth(-.4, .4, nx);
                    double dx = -nx * (sidePower * s * (1 - .85 * b) + 2 * t + 2 * b);
                    double dy = (87 - 5 * Smooth(.18, .44, nx) - 34 * Smooth(.34, 1, nx)) * t
                              - (91 - 26.5 * Smooth(.15, .97, nx)) * b
                              - (py + 22.5) * .52 * Math.Pow(s, .83) * Square(1 - b) * Square(1 - t)
                              - 2.8 * left * Math.Exp(-Square((bottom - 16.5) / 6.2));
                    if (navigation)
                    {
                        // A 35-DIP reading lens cannot inherit a 94-DIP dock's steep
                        // depth: at a half-row crossing that fold throws entire letters
                        // out of sight. A thinner, slightly tilted face keeps the stem
                        // recognizable while the rim shears it across the boundary.
                        // At 100%, about 4 DIP vertically and ~2.5 DIP of lateral tilt.
                        dx = .85 * dx + 13 * (Math.Sqrt(t) - Math.Sqrt(b)) * (1 - .45 * s);
                        dy = .24 * dy - 3.75 * ny * (1 - Math.Max(t, b)) * (1 - .32 * s);
                    }
                    double bevel = Math.Clamp(Math.Max(t, Math.Max(b, s)) * 1.06, 0, 1);
                    // Keep the original focus transition. Bevel controls footprint
                    // and ray sharpness only; it must not control the body tint.
                    bevel *= Smooth(.075, .32, bevel);
                    int i = (y * Width + x) * 4;
                    pixels[i] = (byte)Math.Round(255 * bevel);
                    pixels[i + 1] = Offset(dy);
                    pixels[i + 2] = Offset(dx);
                    pixels[i + 3] = 255; // BGRA, fully opaque: coefficients are not premultiplied.
                }
            }
            var bitmap = BitmapSource.Create(Width, Height, 96, 96, PixelFormats.Bgra32, null, pixels, Width * 4);
            bitmap.Freeze();
            var brush = new ImageBrush(bitmap) { Stretch = Stretch.Fill, TileMode = TileMode.None };
            brush.Freeze();
            return brush;
        }
    }
}
