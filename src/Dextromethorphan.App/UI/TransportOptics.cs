using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;

namespace Dextromethorphan.App.UI;

/// <summary>Theme-safe body tint and the base behind otherwise transparent sibling content.</summary>
public sealed record TransportOpticalProfile(Color Matte, Color Viewport);

/// <summary>
/// A single native lens behind (never around) the transport controls. Its input is a retained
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
    private double _strength = 1;
    private int _tuning = 1;
    private (double Down, double Up) _headroom;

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
        _strength = strength;
        ConfigureShader();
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
        var target = PresentationSource.FromVisual(this)?.CompositionTarget as HwndTarget;
        var software = RenderOptions.ProcessRenderMode == RenderMode.SoftwareOnly
                       || target?.RenderMode == RenderMode.SoftwareOnly;
        if (!_softwareForTesting && !CanUseHardware(RenderCapability.Tier >> 16,
                RenderCapability.IsPixelShaderVersionSupported(2, 0), software))
        {
            StopTracking();
            return;
        }
        _lens ??= OpticalEffect.Create(_softwareForTesting);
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

    private void OnLayoutUpdated(object? sender, EventArgs args) => Reconcile(VisualTreeHelper.GetDpi(this));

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
            _headroom = Headroom(profile.Matte);
        _registeredProfile = profile;
        _registeredSource = source;
        _registration = plan;
        _dpi = dpi;
        _liveBrush = TransportBackdrop.CreateBrush(source, plan, profile);
        RegistrationCount++;
        ConfigureShader();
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
        _lens.SetOptics(plan.Lens, _dpi, CornerRadius, profile.Matte, _headroom, Tunings[_tuning], _strength);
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

    // Bound the tinted central text bed against the active, possibly custom palette.
    // The two RGB extrema bound any chromatic sample in the channel-wise clamp.
    private (double Down, double Up) Headroom(Color matte)
    {
        var foregrounds = new List<(Color Ink, double Ratio)>();
        foreach (var (name, ratio) in InkKeys)
            if (TryFindResource(name) is SolidColorBrush ink)
                foregrounds.Add((ink.Color, Math.Min(ratio, ThemeManager.ContrastRatio(ink.Color, matte))));
        int Bound(int direction)
        {
            const int maxStep = 34;
            int low = 0, high = maxStep + 1;
            while (high - low > 1)
            {
                int step = (low + high) / 2;
                byte Shift(byte c) => (byte)Math.Clamp(c + direction * step, 0, 255);
                var end = Color.FromRgb(Shift(matte.R), Shift(matte.G), Shift(matte.B));
                if (foregrounds.TrueForAll(x => ThemeManager.ContrastRatio(x.Ink, end) + .0001 >= x.Ratio))
                    low = step;
                else high = step;
            }
            return low;
        }
        return (Bound(-1) / 255d, Bound(1) / 255d);
    }
    // A little extra headroom absorbs compositor quantization and small variations
    // at the transition to the bevel. Never demand more than the theme already gives.
    private static readonly (string, double)[] InkKeys =
        [("TextBrush", 4.8), ("TextMutedBrush", 4.8), ("AccentBrush", 3.15), ("MaterialAccentBrush", 3.15)];

    private readonly record struct Tuning(double Bend, double BlurDip, double Face, double Rim,
        double Dispersion, double Glint);
    private static readonly Tuning[] Tunings =
    [
        new(.80, 2.3, .25, .93, .043, .42), // Clear
        new(1.0, 3.8, .25, .94, .079, .54), // Floating Glass
        new(.86, 5.3, .16, .77, .050, .46)  // Smoked
    ];

    private sealed class OpticalEffect : ShaderEffect
    {
        private static readonly Lazy<PixelShader?> Hardware = new(() => Load(ShaderRenderMode.HardwareOnly));
        private static readonly Lazy<PixelShader?> Software = new(() => Load(ShaderRenderMode.SoftwareOnly));
        private static readonly Lazy<ImageBrush> Field = new(SlabField.Create);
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

        private OpticalEffect(PixelShader shader)
        {
            PixelShader = shader;
            SetValue(FieldProperty, Field.Value);
            UpdateShaderValue(InputProperty);
            UpdateShaderValue(FieldProperty);
            UpdateShaderValue(GeometryProperty);
            UpdateShaderValue(RayProperty);
            UpdateShaderValue(FloorProperty);
            UpdateShaderValue(FinishProperty);
            UpdateShaderValue(FrostProperty);
            UpdateShaderValue(GuardProperty);
        }
        protected override Freezable CreateInstanceCore() => new OpticalEffect(PixelShader);
        internal static OpticalEffect? Create(bool software) =>
            (software ? Software : Hardware).Value is { } shader ? new OpticalEffect(shader) : null;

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

        internal void SetOptics(Size size, DpiScale dpi, double radius, Color matte,
            (double Down, double Up) headroom, Tuning tuning, double strength)
        {
            var w = size.Width;
            var h = size.Height;
            var scale = Math.Min(w / SlabField.Width, h / SlabField.Height);
            var gain = (SlabField.Range / 127d) * scale * tuning.Bend * strength;
            SetValue(GeometryProperty, new Point4D(w * .5, h * .5, Math.Clamp(radius, .6, Math.Min(w, h) * .5),
                (dpi.DpiScaleX + dpi.DpiScaleY) * .5));
            SetValue(RayProperty, new Point4D(gain / w, gain / h, 2 / (SlabField.Width * scale), .24));
            SetValue(FloorProperty, new Point4D(matte.R / 255d, matte.G / 255d, matte.B / 255d, tuning.Face));
            var light = matte.R * .2126 + matte.G * .7152 + matte.B * .0722 > 150;
            SetValue(FinishProperty, new Point4D(tuning.Rim, tuning.Dispersion, tuning.Glint * .70, light ? .36 : .82));
            SetValue(FrostProperty, new Point4D(tuning.BlurDip / w, tuning.BlurDip / h, headroom.Down, headroom.Up));
            // The implicit input may include a transparent device-pixel gutter at fractional
            // DPI. Even its outermost bilinear blur taps must hit the actual opaque sibling.
            double padX = (tuning.BlurDip + 1.5 / dpi.DpiScaleX) / w;
            double padY = (tuning.BlurDip + 1.5 / dpi.DpiScaleY) / h;
            SetValue(GuardProperty, new Point4D(padX, padY, 1 - padX, 1 - padY));
        }
    }

    /// <summary>
    /// Geometry, not artwork. One immutable ~207 KiB map evaluates the approved study's
    /// continuous ray equations once per process, so both hardware and the WPF test rasterizer
    /// run exactly the same ps_2_0 fragment shader. It is independent of the window, album,
    /// theme, controls, scrolling and time. No window or video pixels ever enter this map.
    /// </summary>
    private static class SlabField
    {
        internal const int Width = 296, Height = 179, Range = 96;

        internal static ImageBrush Create()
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
                    double bevel = Math.Clamp(Math.Max(t, Math.Max(b, s)) * 1.06, 0, 1);
                    // The soft tail still bends the ray, but is not a second pass of
                    // unrestricted artwork beneath timestamp/artist glyphs. Reserve full
                    // transmission for the unoccupied outer wall of the plate.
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
