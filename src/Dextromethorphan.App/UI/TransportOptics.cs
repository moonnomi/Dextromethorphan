using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;

namespace Dextromethorphan.App.UI;

/// <summary>A contrast-bounded color set for the transport's optical film.</summary>
public sealed record TransportOpticalProfile(Color Smoke, Color Transmission, Color Reflection, double ArtworkStrength);

/// <summary>
/// One retained, decorative GPU layer behind the real playback controls. It samples the mini-player
/// image that AsyncArtwork already decoded/cached. It has no decoder, desktop capture, render loop,
/// or interop window. On software/remote or reduced-effects surfaces this visual renders nothing.
/// </summary>
public sealed class TransportOptics : FrameworkElement
{
    public static readonly DependencyProperty ProfileProperty = DependencyProperty.Register(
        nameof(Profile), typeof(TransportOpticalProfile), typeof(TransportOptics), new PropertyMetadata(null, OnInputsChanged));
    public static readonly DependencyProperty ArtworkProperty = DependencyProperty.Register(
        nameof(Artwork), typeof(ImageSource), typeof(TransportOptics), new PropertyMetadata(null, OnInputsChanged));
    public static readonly DependencyProperty UseArtworkProperty = DependencyProperty.Register(
        nameof(UseArtwork), typeof(bool), typeof(TransportOptics), new PropertyMetadata(false, OnInputsChanged));
    public static readonly DependencyProperty AnimateArtworkProperty = DependencyProperty.Register(
        nameof(AnimateArtwork), typeof(bool), typeof(TransportOptics), new PropertyMetadata(false));
    private static readonly DependencyPropertyKey IsActivePropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(IsActive), typeof(bool), typeof(TransportOptics), new PropertyMetadata(false));
    public static readonly DependencyProperty IsActiveProperty = IsActivePropertyKey.DependencyProperty;

    private OpticalEffect? _lens;
    private ImageSource? _presentedArt;
    private bool _softwareForTesting;
    private double _refraction = 1;

    public TransportOptics()
    {
        Focusable = false;
        IsHitTestVisible = false;
        Loaded += (_, _) =>
        {
            RenderCapability.TierChanged += OnTierChanged;
            Refresh();
        };
        Unloaded += (_, _) =>
        {
            RenderCapability.TierChanged -= OnTierChanged;
            ClearLens();
        };
        IsEnabledChanged += (_, _) => Refresh();
    }

    public TransportOpticalProfile? Profile
    {
        get => (TransportOpticalProfile?)GetValue(ProfileProperty);
        set => SetValue(ProfileProperty, value);
    }

    public ImageSource? Artwork
    {
        get => (ImageSource?)GetValue(ArtworkProperty);
        set => SetValue(ArtworkProperty, value);
    }

    public bool UseArtwork
    {
        get => (bool)GetValue(UseArtworkProperty);
        set => SetValue(UseArtworkProperty, value);
    }

    public bool AnimateArtwork
    {
        get => (bool)GetValue(AnimateArtworkProperty);
        set => SetValue(AnimateArtworkProperty, value);
    }

    public bool IsActive => (bool)GetValue(IsActiveProperty);
    internal bool ContainsArtwork => _presentedArt is not null;

    internal static bool CanUseHardware(int tier, bool supportsShader, bool softwareRendering) =>
        tier >= 2 && supportsShader && !softwareRendering;

    // Internal, per-instance seams for a deterministic WPF RenderTargetBitmap test.
    // There is no production or command-line setting to enable software shading.
    internal void SetSoftwareRenderForTesting(bool enabled)
    {
        if (_softwareForTesting == enabled) return;
        _softwareForTesting = enabled;
        ClearLens();
        Refresh();
    }

    internal void SetRefractionStrengthForTesting(double strength)
    {
        _refraction = strength;
        Refresh();
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        Refresh();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        Refresh();
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        if (IsActive)
            // Gives WPF a bounded target without leaking a bright or unfiltered input
            // when the hardware-only effect cannot run on a particular composition surface.
            drawingContext.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
    }

    private static void OnInputsChanged(DependencyObject source, DependencyPropertyChangedEventArgs args) =>
        ((TransportOptics)source).Refresh();

    private void OnTierChanged(object? sender, EventArgs args)
    {
        if (Dispatcher.CheckAccess()) Refresh();
        else _ = Dispatcher.InvokeAsync(Refresh);
    }

    private void Refresh()
    {
        var (w, h) = (RenderSize.Width, RenderSize.Height);
        var dpi = VisualTreeHelper.GetDpi(this);
        // Upper bound on the GPU render target even on unusual multi-monitor/maximized layouts.
        // Ordinary 4K playback docks stay well within it.
        if (!IsLoaded || !IsEnabled || Profile is not { } profile || w < 34 || h < 34
            || w * h * dpi.DpiScaleX * dpi.DpiScaleY > 800_000)
        {
            ClearLens();
            return;
        }

        var target = PresentationSource.FromVisual(this)?.CompositionTarget as HwndTarget;
        var software = RenderOptions.ProcessRenderMode == RenderMode.SoftwareOnly
                       || target?.RenderMode == RenderMode.SoftwareOnly;
        if (!_softwareForTesting && !CanUseHardware(RenderCapability.Tier >> 16,
                RenderCapability.IsPixelShaderVersionSupported(2, 0), software))
        {
            ClearLens();
            return;
        }

        if (_lens is null)
        {
            // Create() can fail safely if a package is missing or the resource is unreadable.
            // The native brush plate underneath always remains present.
            _lens = OpticalEffect.Create(_softwareForTesting);
            if (_lens is null) return;
            Effect = _lens;
            SetValue(IsActivePropertyKey, true);
            InvalidateVisual();
        }

        _lens.SetGeometry(w, h, 16, _refraction);
        _lens.SetProfile(profile);
        var art = UseArtwork ? Artwork : null;
        if (ReferenceEquals(art, _presentedArt)) return;
        if (art is null)
        {
            _lens.SetBackdrop(null);
        }
        else
        {
            var texture = new ImageBrush(art) { Stretch = Stretch.Fill };
            if (texture.CanFreeze) texture.Freeze();
            _lens.SetBackdrop(texture);
        }
        _presentedArt = art;
        BeginAnimation(OpacityProperty, null);
        if (art is not null && !_softwareForTesting && MotionPolicy.IsEnabled(AnimateArtwork))
            BeginAnimation(OpacityProperty,
                new DoubleAnimation(0.68, 1, TimeSpan.FromMilliseconds(220))
                {
                    EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
                    FillBehavior = FillBehavior.Stop
                });
    }

    private void ClearLens()
    {
        if (_lens is null) return;
        _presentedArt = null;
        _lens = null;
        Effect = null;
        BeginAnimation(OpacityProperty, null);
        SetValue(IsActivePropertyKey, false);
        InvalidateVisual();
    }

    private sealed class OpticalEffect : ShaderEffect
    {
        private static readonly Lazy<PixelShader?> Hardware = new(() => Load(ShaderRenderMode.HardwareOnly));
        private static readonly Lazy<PixelShader?> Software = new(() => Load(ShaderRenderMode.SoftwareOnly));
        private static readonly Lazy<ImageBrush> EmptyTexture = new(() =>
        {
            // WPF requires a texture-backed brush, even in the no-cover branch.
            var pixel = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Pbgra32, null, new byte[4], 4);
            pixel.Freeze();
            var brush = new ImageBrush(pixel);
            brush.Freeze();
            return brush;
        });

        private static readonly DependencyProperty BackdropProperty =
            RegisterPixelShaderSamplerProperty("Backdrop", typeof(OpticalEffect), 0, SamplingMode.Bilinear);
        private static readonly DependencyProperty GeometryProperty = Constant("Geometry", 0);
        private static readonly DependencyProperty SmokeProperty = Constant("Smoke", 1);
        private static readonly DependencyProperty TransmissionProperty = Constant("Transmission", 2);
        private static readonly DependencyProperty ReflectionProperty = Constant("Reflection", 3);

        private static DependencyProperty Constant(string name, int register) =>
            DependencyProperty.Register(name, typeof(Point4D), typeof(OpticalEffect),
                new UIPropertyMetadata(new Point4D(), PixelShaderConstantCallback(register)));

        private OpticalEffect(PixelShader shader)
        {
            PixelShader = shader;
            SetBackdrop(null);
            UpdateShaderValue(BackdropProperty);
            UpdateShaderValue(GeometryProperty);
            UpdateShaderValue(SmokeProperty);
            UpdateShaderValue(TransmissionProperty);
            UpdateShaderValue(ReflectionProperty);
        }

        protected override Freezable CreateInstanceCore() => new OpticalEffect(PixelShader);

        internal static OpticalEffect? Create(bool software) =>
            (software ? Software : Hardware).Value is { } shader ? new OpticalEffect(shader) : null;

        private static PixelShader? Load(ShaderRenderMode mode)
        {
            try
            {
                // This is checked-in FXC output, compiled offline from TransportOptics.hlsl.
                var shader = new PixelShader { ShaderRenderMode = mode };
                var resource = Application.GetResourceStream(
                    new Uri("/Dextromethorphan;component/UI/TransportOptics.ps", UriKind.Relative));
                if (resource is null) return null;
                using var bytecode = resource.Stream;
                shader.SetStreamSource(bytecode);
                shader.Freeze();
                return shader;
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or ArgumentException or NotSupportedException)
            {
                return null;
            }
        }

        internal void SetGeometry(double w, double h, double r, double strength) =>
            SetValue(GeometryProperty, new Point4D(w, h, r, strength));

        internal void SetBackdrop(ImageBrush? brush) => SetValue(BackdropProperty, brush ?? EmptyTexture.Value);

        internal void SetProfile(TransportOpticalProfile profile)
        {
            static Point4D ShaderColor(Color c, double a) => new(c.R / 255d, c.G / 255d, c.B / 255d, a);
            SetValue(SmokeProperty, ShaderColor(profile.Smoke, profile.ArtworkStrength));
            SetValue(TransmissionProperty, ShaderColor(profile.Transmission, 1));
            SetValue(ReflectionProperty, ShaderColor(profile.Reflection, 1));
        }
    }
}
