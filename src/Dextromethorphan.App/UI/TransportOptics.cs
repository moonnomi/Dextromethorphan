using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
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
        nameof(NavigationLens), typeof(bool), typeof(TransportOptics), new PropertyMetadata(false, (d, _) =>
        {
            var optics = (TransportOptics)d;
            optics.StopTracking(); // A clear lens needs no blurred view, so its effect is built differently.
            optics.RefreshPolicy();
        }));
    /// <summary>How far the face enlarges what it covers; a travelling sidebar lens lifts off the rail.</summary>
    public static readonly DependencyProperty MagnificationProperty = DependencyProperty.Register(
        nameof(Magnification), typeof(double), typeof(TransportOptics), new PropertyMetadata(0d, OnTuningChanged),
        static v => double.IsFinite((double)v) && (double)v is >= 0 and <= .5);
    private static void OnTuningChanged(DependencyObject d, DependencyPropertyChangedEventArgs _) => ((TransportOptics)d).ConfigureShader();
    private static readonly DependencyPropertyKey IsActivePropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(IsActive), typeof(bool), typeof(TransportOptics), new PropertyMetadata(false));
    public static readonly DependencyProperty IsActiveProperty = IsActivePropertyKey.DependencyProperty;

    private LiquidGlassEffect? _lens;
    private GlassBackdrop? _backdrop;
    private Visual? _content;
    private FrameworkElement? _registeredSource;
    private TransportOpticalProfile? _registeredProfile;
    private TransportBackdropPlan? _registration;
    private Window? _window;
    private DpiScale _dpi;
    private bool _watchingLayout;
    private bool _softwareForTesting;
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
    public double Magnification
    {
        get => (double)GetValue(MagnificationProperty);
        set => SetValue(MagnificationProperty, value);
    }
    public bool IsActive => (bool)GetValue(IsActiveProperty);
    internal bool HasBackdrop => _registration is not null;
    internal int RecordCount => _backdrop?.RecordCount ?? 0;
    internal int RegistrationCount { get; private set; }

    internal static bool CanUseHardware(int tier, bool supportsShader, bool softwareRendering) =>
        tier >= 2 && supportsShader && !softwareRendering;

    // Test seam only. Shipping on a software surface uses the normal native matte control.
    internal void SetSoftwareRenderForTesting(bool enabled)
    {
        if (_softwareForTesting == enabled) return;
        _softwareForTesting = enabled;
        StopTracking();
        RefreshPolicy();
    }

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
    protected override int VisualChildrenCount => _content is null ? 0 : 1;
    protected override Visual GetVisualChild(int index) =>
        index == 0 && _content is { } content ? content : throw new ArgumentOutOfRangeException(nameof(index));
    private void ShowContent(Visual? content)
    {
        if (ReferenceEquals(content, _content)) return;
        if (_content is { } old) RemoveVisualChild(old);
        _content = content;
        if (content is not null) AddVisualChild(content);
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
        _backdrop ??= new GlassBackdrop(frosted: !NavigationLens);
        _lens ??= LiquidGlassEffect.Create(_softwareForTesting, _backdrop.Soft);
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
        if (_lens is null || _backdrop is null || Profile is not { } profile || BackdropSource is not { } source ||
            TransportBackdrop.TryGetPlan(this, source, BackdropViewport) is not { } plan)
        {
            ClearRegistration();
            return;
        }
        if (ReferenceEquals(source, _registeredSource) && ReferenceEquals(profile, _registeredProfile)
            && _registration == plan && _dpi.Equals(dpi))
            return;
        if (!NavigationLens && !ReferenceEquals(profile, _registeredProfile))
            _contrastRange = ContrastRange(profile.Matte);
        bool shaderSizeOrColorChanged = _registration?.Lens != plan.Lens || !_dpi.Equals(dpi)
            || !ReferenceEquals(profile, _registeredProfile);
        _registeredProfile = profile;
        _registeredSource = source;
        _registration = plan;
        _dpi = dpi;
        // Sliding the lens moves a viewbox inside retained brushes; WPF redraws from those alone.
        _backdrop.Update(source, plan, profile, dpi.PixelsPerDip);
        RegistrationCount++;
        if (shaderSizeOrColorChanged) ConfigureShader();
        if (!IsActive)
        {
            Effect = _lens;
            ShowContent(_backdrop.Sharp);
            SetValue(IsActivePropertyKey, true);
        }
    }

    private void ConfigureShader()
    {
        if (_lens is null || _registeredProfile is not { } profile || _registration is not { } plan) return;
        var accent = TryFindResource(GlassMaterials.MaterialAccent) is SolidColorBrush ink ? ink.Color : profile.Matte;
        _lens.SetOptics(new(plan.Lens, _dpi, CornerRadius, profile.Matte, _contrastRange,
            RefractionStrength, TintDensity, accent, Magnification));
    }
    private void ClearRegistration()
    {
        _backdrop?.Detach();
        _registration = null;
        _registeredProfile = null;
        _registeredSource = null;
        if (!IsActive) return;
        Effect = null;
        ShowContent(null);
        SetValue(IsActivePropertyKey, false);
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
        _backdrop = null; // release its surfaces while hidden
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
}
