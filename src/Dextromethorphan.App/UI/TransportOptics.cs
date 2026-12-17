using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using System.Windows.Threading;

namespace Dextromethorphan.App.UI;

/// <summary>Theme-safe matte beneath the controls and base for the sampled viewport.</summary>
public sealed record TransportOpticalProfile(Color Matte, Color Viewport);

/// <summary>
/// One retained GPU lens behind real controls. Snapshots only the small physical overlap
/// with an opted-in sibling, at rest, with no desktop capture, image decode, or render loop.
/// </summary>
public sealed class TransportOptics : FrameworkElement
{
    private const int SettleMilliseconds = 210;
    private const int MinCaptureInterval = 340;

    public static readonly DependencyProperty ProfileProperty = DependencyProperty.Register(
        nameof(Profile), typeof(TransportOpticalProfile), typeof(TransportOptics),
        new PropertyMetadata(null, (d, _) => ((TransportOptics)d).RequestCapture()));
    public static readonly DependencyProperty BackdropSourceProperty = DependencyProperty.Register(
        nameof(BackdropSource), typeof(FrameworkElement), typeof(TransportOptics),
        new PropertyMetadata(null, (d, _) => ((TransportOptics)d).OnBackdropReplaced()));
    public static readonly DependencyProperty BackdropViewportProperty = DependencyProperty.Register(
        nameof(BackdropViewport), typeof(FrameworkElement), typeof(TransportOptics),
        new PropertyMetadata(null, (d, _) => ((TransportOptics)d).OnBackdropReplaced()));
    private static readonly DependencyPropertyKey IsActivePropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(IsActive), typeof(bool), typeof(TransportOptics), new PropertyMetadata(false));
    public static readonly DependencyProperty IsActiveProperty = IsActivePropertyKey.DependencyProperty;

    private static readonly HashSet<string> VisualChanges = new(StringComparer.Ordinal)
    {
        "CurrentView", "SearchText", "SelectedCard", "SelectedTrack", "SelectedFolder",
        "GalleryRows", "HasGalleryResults", "IsCollectionDetailOpen", "AlbumTileSize", "Density",
        "QueueVisible", "QueuePanelExpanded", "QueuePanelCollapsed", "QueuePanelDockSide",
        "CurrentArtworkPath", "LibraryStateKind"
    };

    private readonly DispatcherTimer _settle;
    private OpticalEffect? _lens;
    private FrameworkElement? _observedSource;
    private FrameworkElement? _observedViewport;
    private INotifyPropertyChanged? _observedViewModel;
    private Window? _window;
    private BitmapSource? _snapshot;
    private Rect _lastCrop;
    private double _overlap;
    private double _sampleLeft;
    private double _sampleRight;
    private bool _fresh;
    private long _lastCapture;
    private bool _softwareForTesting;
    private double _refraction = 1;
    private int _tuningIndex = 1;

    public TransportOptics()
    {
        Focusable = false;
        IsHitTestVisible = false;
        _settle = new DispatcherTimer(DispatcherPriority.ContextIdle, Dispatcher);
        _settle.Tick += (_, _) =>
        {
            _settle.Stop();
            Capture();
        };
        Loaded += (_, _) =>
        {
            RenderCapability.TierChanged += OnTierChanged;
            _window = Window.GetWindow(this);
            if (_window is not null) _window.StateChanged += OnWindowStateChanged;
            RequestCapture();
        };
        Unloaded += (_, _) =>
        {
            RenderCapability.TierChanged -= OnTierChanged;
            if (_window is not null) _window.StateChanged -= OnWindowStateChanged;
            _window = null;
            Clear();
        };
        IsEnabledChanged += (_, _) => RequestCapture();
        IsVisibleChanged += (_, _) => RequestCapture();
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

    public bool IsActive => (bool)GetValue(IsActiveProperty);
    internal bool HasBackdrop => _fresh && _snapshot is not null;
    internal int CaptureCount { get; private set; }
    internal double LastCaptureMilliseconds { get; private set; }
    internal BitmapSource? SnapshotForTesting => _snapshot;

    internal static bool CanUseHardware(int tier, bool supportsShader, bool softwareRendering) =>
        tier >= 2 && supportsShader && !softwareRendering;

    // Internal test seams only. The production has no setting to force software effects.
    internal void SetSoftwareRenderForTesting(bool enabled)
    {
        if (_softwareForTesting == enabled) return;
        _softwareForTesting = enabled;
        Clear();
        RequestCapture();
    }

    internal void SetRefractionStrengthForTesting(double strength)
    {
        _refraction = strength;
        ConfigureShader();
    }

    internal void SetTuningForTesting(int preset)
    {
        if ((uint)preset >= Tunings.Length) throw new ArgumentOutOfRangeException(nameof(preset));
        _tuningIndex = preset;
        ConfigureShader();
    }

    internal void CaptureNowForTesting()
    {
        _settle.Stop();
        Capture();
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        RequestCapture();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        RequestCapture();
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        if (IsActive)
            // Transparent input establishes the bounds; there is never unfiltered art
            // to leak if a hardware driver can't execute the optical shader.
            drawingContext.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
    }

    private void OnWindowStateChanged(object? sender, EventArgs args) => RequestCapture();
    private void OnTierChanged(object? sender, EventArgs args)
    {
        if (Dispatcher.CheckAccess()) RequestCapture();
        else _ = Dispatcher.InvokeAsync(RequestCapture);
    }

    private void OnBackdropReplaced()
    {
        Clear();
        RequestCapture();
    }

    private bool Prepare()
    {
        var (w, h) = (RenderSize.Width, RenderSize.Height);
        var dpi = VisualTreeHelper.GetDpi(this);
        if (!IsLoaded || !IsVisible || !IsEnabled || Profile is null
            || BackdropSource is not { IsVisible: true } source
            || w < 34 || h < 34 || _window?.WindowState == WindowState.Minimized
            || w * h * dpi.DpiScaleX * dpi.DpiScaleY > 800_000
            || ReferenceEquals(source, this) || IsAncestorOf(source) || source.IsAncestorOf(this))
        {
            Clear();
            return false;
        }

        var target = PresentationSource.FromVisual(this)?.CompositionTarget as HwndTarget;
        var software = RenderOptions.ProcessRenderMode == RenderMode.SoftwareOnly
                       || target?.RenderMode == RenderMode.SoftwareOnly;
        if (!_softwareForTesting && !CanUseHardware(RenderCapability.Tier >> 16,
                RenderCapability.IsPixelShaderVersionSupported(2, 0), software))
        {
            Clear();
            return false;
        }

        _lens ??= OpticalEffect.Create(_softwareForTesting);
        if (_lens is null)
        {
            Clear();
            return false;
        }
        Observe(source);
        ObserveViewport(BackdropViewport);
        return true;
    }

    private void RequestCapture()
    {
        if (!Prepare()) return;
        // Keep the same shape but make its upper lip optically plain while moving:
        // the real underlying pixels show through instead of a stale double image.
        if (_fresh)
        {
            _fresh = false;
            ConfigureShader();
        }
        _settle.Stop();
        var elapsed = _lastCapture == 0 ? MinCaptureInterval : Stopwatch.GetElapsedTime(_lastCapture).TotalMilliseconds;
        _settle.Interval = TimeSpan.FromMilliseconds(Math.Max(SettleMilliseconds, MinCaptureInterval - elapsed));
        _settle.Start();
    }

    private void Capture()
    {
        if (!Prepare() || BackdropSource is not { } source || Profile is not { } profile || _lens is not { } lens)
            return;
        if (TransportBackdrop.Capture(this, source, BackdropViewport, profile.Matte, profile.Viewport) is not { } frame)
        {
            // Leave the observer available for the next meaningful layout/source change.
            ClearSnapshot();
            return;
        }

        _lastCapture = Stopwatch.GetTimestamp();
        CaptureCount++;
        LastCaptureMilliseconds = frame.Milliseconds;
        _snapshot = frame.Image;
        _overlap = frame.Plan.Overlap;
        _sampleLeft = frame.Plan.Destination.Left * RenderSize.Width / frame.Plan.Width;
        _sampleRight = frame.Plan.Destination.Right * RenderSize.Width / frame.Plan.Width;
        _lastCrop = frame.Plan.Crop;
        _fresh = true;
        var brush = new ImageBrush(frame.Image) { Stretch = Stretch.Fill };
        brush.Freeze();
        lens.SetBackdrop(brush);
        ConfigureShader();
        if (!IsActive)
        {
            Effect = lens;
            SetValue(IsActivePropertyKey, true);
            InvalidateVisual();
        }
    }

    private void ConfigureShader()
    {
        if (_lens is null || Profile is not { } profile) return;
        var w = Math.Max(1, RenderSize.Width);
        var h = Math.Max(1, RenderSize.Height);
        _lens.SetOptics(w, h, profile.Matte, _overlap, _sampleLeft, _sampleRight, Tunings[_tuningIndex], _refraction, _fresh);
    }

    private void Observe(FrameworkElement? source)
    {
        if (ReferenceEquals(source, _observedSource)) return;
        if (_observedSource is { } old)
        {
            old.SizeChanged -= OnSourceSizeChanged;
            old.DataContextChanged -= OnSourceDataContextChanged;
            old.RemoveHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(OnSourceScrollChanged));
            old.RemoveHandler(AsyncArtwork.ArtworkLoadedEvent, new RoutedEventHandler(OnSourceArtworkLoaded));
        }
        _observedSource = source;
        ObserveViewModel(source?.DataContext as INotifyPropertyChanged);
        if (source is null) return;
        source.SizeChanged += OnSourceSizeChanged;
        source.DataContextChanged += OnSourceDataContextChanged;
        source.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(OnSourceScrollChanged), true);
        source.AddHandler(AsyncArtwork.ArtworkLoadedEvent, new RoutedEventHandler(OnSourceArtworkLoaded), true);
    }

    private void ObserveViewport(FrameworkElement? viewport)
    {
        if (ReferenceEquals(viewport, _observedViewport)) return;
        if (_observedViewport is not null) _observedViewport.SizeChanged -= OnSourceSizeChanged;
        _observedViewport = viewport;
        if (viewport is not null) viewport.SizeChanged += OnSourceSizeChanged;
    }

    private void ObserveViewModel(INotifyPropertyChanged? model)
    {
        if (ReferenceEquals(_observedViewModel, model)) return;
        if (_observedViewModel is not null) _observedViewModel.PropertyChanged -= OnVisualContentChanged;
        _observedViewModel = model;
        if (model is not null) model.PropertyChanged += OnVisualContentChanged;
    }

    private void OnSourceSizeChanged(object sender, SizeChangedEventArgs args) => RequestCapture();
    private void OnSourceDataContextChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        ObserveViewModel(args.NewValue as INotifyPropertyChanged);
        RequestCapture();
    }

    private void OnSourceScrollChanged(object sender, ScrollChangedEventArgs args)
    {
        if (args.HorizontalChange != 0 || args.VerticalChange != 0 || args.ExtentHeightChange != 0 || args.ViewportHeightChange != 0)
            RequestCapture();
    }

    private void OnSourceArtworkLoaded(object sender, RoutedEventArgs args)
    {
        if (_observedSource is null || args.OriginalSource is not FrameworkElement art) return;
        try
        {
            if (_snapshot is null || art.TransformToVisual(_observedSource).TransformBounds(new Rect(art.RenderSize)).IntersectsWith(_lastCrop))
                RequestCapture();
        }
        catch (InvalidOperationException) { /* Recycled artwork no longer in the viewport. */ }
    }

    private void OnVisualContentChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is { } name && !VisualChanges.Contains(name)) return;
        if (Dispatcher.CheckAccess()) RequestCapture();
        else _ = Dispatcher.InvokeAsync(RequestCapture);
    }

    private void ClearSnapshot()
    {
        _snapshot = null;
        _fresh = false;
        _lens?.SetBackdrop(null);
        if (!IsActive) return;
        Effect = null;
        SetValue(IsActivePropertyKey, false);
        InvalidateVisual();
    }

    private void Clear()
    {
        _settle.Stop();
        Observe(null);
        ObserveViewport(null);
        ClearSnapshot();
        _lens = null;
    }

    // Three deliberate optical settings, compared on the same WPF crops. Colors are
    // kept in the theme; presets change only the glass's ray and transmission.
    private readonly record struct LensTuning(double Bend, double Magnification, double Softness,
        double Transmission, double Reflection, double Dispersion);
    private static readonly LensTuning[] Tunings =
    [
        new(7, .007, .42, .94, .070, .34),    // Clear
        new(12, .014, .86, .86, .100, .68),  // Liquid
        new(10, .010, 2.28, .64, .118, .56)  // Smoked
    ];

    private sealed class OpticalEffect : ShaderEffect
    {
        private static readonly Lazy<PixelShader?> Hardware = new(() => Load(ShaderRenderMode.HardwareOnly));
        private static readonly Lazy<PixelShader?> Software = new(() => Load(ShaderRenderMode.SoftwareOnly));
        private static readonly Lazy<ImageBrush> EmptyTexture = new(() =>
        {
            var pixel = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Pbgra32, null, new byte[4], 4);
            pixel.Freeze();
            var brush = new ImageBrush(pixel);
            brush.Freeze();
            return brush;
        });

        private static readonly DependencyProperty BackdropProperty =
            RegisterPixelShaderSamplerProperty("Backdrop", typeof(OpticalEffect), 0, SamplingMode.Bilinear);

        private static readonly DependencyProperty GeometryProperty = Constant("Geometry", 0);
        private static readonly DependencyProperty RayProperty = Constant("Ray", 1);
        private static readonly DependencyProperty FloorProperty = Constant("Floor", 2);
        private static readonly DependencyProperty FinishProperty = Constant("Finish", 3);
        private static readonly DependencyProperty PaneProperty = Constant("Pane", 4);

        private static DependencyProperty Constant(string name, int register) =>
            DependencyProperty.Register(name, typeof(Point4D), typeof(OpticalEffect),
                new UIPropertyMetadata(new Point4D(), PixelShaderConstantCallback(register)));

        private OpticalEffect(PixelShader shader)
        {
            PixelShader = shader;
            SetBackdrop(null);
            UpdateShaderValue(BackdropProperty);
            UpdateShaderValue(GeometryProperty);
            UpdateShaderValue(RayProperty);
            UpdateShaderValue(FloorProperty);
            UpdateShaderValue(FinishProperty);
            UpdateShaderValue(PaneProperty);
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

        internal void SetBackdrop(ImageBrush? brush) => SetValue(BackdropProperty, brush ?? EmptyTexture.Value);

        internal void SetOptics(double w, double h, Color floor, double overlap,
            double left, double right, LensTuning optics, double strength, bool fresh)
        {
            SetValue(GeometryProperty, new Point4D(w, h, 16, fresh ? 1 : 0));
            SetValue(RayProperty, new Point4D(1 / w, 1 / h, optics.Bend * strength, optics.Magnification * strength));
            SetValue(FloorProperty, new Point4D(floor.R / 255d, floor.G / 255d, floor.B / 255d, overlap));
            SetValue(FinishProperty, new Point4D(optics.Softness, optics.Transmission, optics.Reflection, optics.Dispersion));
            SetValue(PaneProperty, new Point4D(w * .5 - left, right - w * .5, 0, 0));
        }
    }
}
