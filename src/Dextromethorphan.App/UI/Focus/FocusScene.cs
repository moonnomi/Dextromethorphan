using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using Dextromethorphan.Core.Models;

namespace Dextromethorphan.App.UI.Focus;

/// <summary>Feeds the focus shaders. The whole picture is one draw on the GPU.</summary>
internal sealed class FocusSceneEffect : ShaderEffect
{
    private static readonly Dictionary<FocusVisualizer, PixelShader?> Shaders = [];
    private static readonly DependencyProperty SpectrumProperty = Sampler("Spectrum", 0);
    private static readonly DependencyProperty WashProperty = Sampler("Wash", 1);
    private static readonly DependencyProperty OldWashProperty = Sampler("OldWash", 2);
    private static readonly DependencyProperty[] Constants = Enumerable.Range(0, 7).Select(register =>
        DependencyProperty.Register("C" + register, typeof(Point4D), typeof(FocusSceneEffect),
            new UIPropertyMetadata(new Point4D(), PixelShaderConstantCallback(register)))).ToArray();

    private static DependencyProperty Sampler(string name, int register) =>
        RegisterPixelShaderSamplerProperty(name, typeof(FocusSceneEffect), register, SamplingMode.Bilinear);

    private FocusSceneEffect(PixelShader shader, Brush spectrum)
    {
        PixelShader = shader;
        SetValue(SpectrumProperty, spectrum);
        UpdateShaderValue(SpectrumProperty);
        UpdateShaderValue(WashProperty);
        UpdateShaderValue(OldWashProperty);
        foreach (var constant in Constants) UpdateShaderValue(constant);
    }

    protected override Freezable CreateInstanceCore() => new FocusSceneEffect(PixelShader, (Brush)GetValue(SpectrumProperty));

    internal static FocusSceneEffect? Create(FocusVisualizer style, BitmapSource spectrum) =>
        ShaderFor(style) is { } shader ? new FocusSceneEffect(shader, new ImageBrush(spectrum)) : null;

    internal void Show(FocusVisualizer style) => PixelShader = ShaderFor(style);

    /// <summary>Null where shader model 3 is missing (a virtual machine, a remote session).</summary>
    internal static PixelShader? ShaderFor(FocusVisualizer style)
    {
        if (!RenderCapability.IsPixelShaderVersionSupported(3, 0)) return null;
        if (!Shaders.TryGetValue(style, out var shader)) Shaders[style] = shader = Load(style);
        return shader;
    }

    private static PixelShader? Load(FocusVisualizer style)
    {
        try
        {
            var shader = new PixelShader { ShaderRenderMode = ShaderRenderMode.HardwareOnly };
            var resource = Application.GetResourceStream(new Uri($"/Dextromethorphan;component/UI/Focus/Focus{style}.ps", UriKind.Relative));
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

    internal void SetWashes(BitmapSource current, BitmapSource previous)
    {
        SetValue(WashProperty, Frozen(current));
        SetValue(OldWashProperty, Frozen(previous));
    }

    private static ImageBrush Frozen(BitmapSource image)
    {
        var brush = new ImageBrush(image);
        brush.Freeze();
        return brush;
    }

    internal void Set(int register, double x, double y, double z, double w) =>
        SetValue(Constants[register], new Point4D(x, y, z, w));
}

/// <summary>
/// The backdrop element: keeps the spectrum's recent past, blends one cover into the next and one
/// style into another.
/// </summary>
internal sealed class FocusBackdrop : FrameworkElement
{
    /// <summary>
    /// WPF gives a shader effect a new scratch picture for every frame. Up to about a megabyte the
    /// graphics driver reuses the last one; larger ones pile up, half a gigabyte of them at 144
    /// frames per second. Splitting the picture instead would cost a whole refresh per part.
    /// </summary>
    internal const double LargestPicture = 250_000; // pixels of four bytes
    private const int History = 32;
    private const double RowSeconds = MusicPulse.AnalysisInterval;
    private readonly WriteableBitmap _spectrum = new(MusicPulse.BandCount, History, 96, 96, PixelFormats.Bgr32, null);
    private readonly byte[] _rows = new byte[MusicPulse.BandCount * History * 4];
    private readonly FocusSceneEffect? _effect;
    private FocusVisualizer _style, _nextStyle;
    private CoverPalette _palette = CoverPalette.FromColor(Color.FromRgb(96, 110, 140));
    private (Vector3D First, Vector3D Second, Vector3D Third) _from, _to;
    private double _seconds = 40, _sinceRow, _mix = 1, _strength = 1, _flown;
    private Brush? _still;
    private bool _paletteChanged = true;

    internal FocusBackdrop(FocusVisualizer style = FocusVisualizer.Ribbons)
    {
        IsHitTestVisible = false;
        _style = _nextStyle = style;
        _effect = FocusSceneEffect.Create(style, _spectrum);
        Effect = _effect;
        _to = _from = Lights(_palette);
        _effect?.SetWashes(_palette.Wash, _palette.Wash);
        UpdateStill();
    }

    internal bool IsLive => _effect is not null;
    /// <summary>The cover's leading colour, blended along with the scene.</summary>
    internal Color Tint { get; private set; } = Colors.White;

    /// <summary>The style on its way in; the one on screen fades out first.</summary>
    internal FocusVisualizer Visualizer
    {
        get => _nextStyle;
        set { if (FocusSceneEffect.ShaderFor(value) is not null) _nextStyle = value; }
    }

    /// <summary>Pixels per unit to paint at; the picture is soft by nature and enlarged afterwards.</summary>
    internal double Resolution(double width, double height) =>
        IsLive ? PictureScale(width, height) : Math.Min(1, 1100 / Math.Max(1, height));
    internal static double PictureScale(double width, double height) =>
        Math.Min(1, Math.Sqrt(LargestPicture / Math.Max(1, width * height)));

    internal void SetPalette(CoverPalette palette, bool blend)
    {
        var previous = _palette;
        _from = Mixed();
        _to = Lights(palette);
        _palette = palette;
        _mix = blend ? 0 : 1;
        _paletteChanged = true;
        _effect?.SetWashes(palette.Wash, previous.Wash);
        UpdateStill();
    }

    /// <param name="cover">Centre of the cover and half its size, in this element's units.</param>
    internal void Step(double seconds, MusicPulse pulse, Rect cover, double words, double brightness, bool moving)
    {
        double width = Math.Max(1, ActualWidth), height = Math.Max(1, ActualHeight);
        if (moving) _seconds += seconds * (1 + .7 * pulse.Level);
        _mix = Math.Min(1, _mix + seconds / 1.6);
        var mix = _mix * _mix * (3 - 2 * _mix);
        var lights = Mixed();
        Tint = ToColor(lights.First);
        if (_effect is null) { Opacity = brightness; return; }

        if (_style != _nextStyle)
        {
            _strength = moving ? Math.Max(0, _strength - seconds / .22) : 0;
            if (_strength <= 0)
            {
                _style = _nextStyle;
                _effect.Show(_style);
            }
        }
        else _strength = moving ? Math.Min(1, _strength + seconds / .55) : 1;
        if (moving) _flown += seconds * (.030 + .075 * pulse.Level + .34 * pulse.Beat * pulse.Beat);

        _sinceRow += seconds;
        if (moving && _sinceRow >= RowSeconds)
        {
            _sinceRow = Math.Min(_sinceRow - RowSeconds, RowSeconds);
            WriteRow(pulse.Bands);
        }
        var strength = _strength * _strength * (3 - 2 * _strength);
        _effect.Set(0, width / height, _seconds, pulse.Bass, pulse.Level);
        _effect.Set(1, mix, pulse.Beat, brightness, words);
        _effect.Set(2, (cover.X + cover.Width / 2 - width / 2) / height, (cover.Y + cover.Height / 2) / height - .5,
            cover.Height / 2 / height, .40 - .04 * words);
        if (_paletteChanged)
        {
            _effect.Set(3, lights.First.X, lights.First.Y, lights.First.Z, 0);
            _effect.Set(4, lights.Second.X, lights.Second.Y, lights.Second.Z, 0);
            _effect.Set(5, lights.Third.X, lights.Third.Y, lights.Third.Z, 0);
            _paletteChanged = _mix < 1;
        }
        _effect.Set(6, strength, _flown, 0, 0);
    }

    private void WriteRow(double[] bands)
    {
        const int stride = MusicPulse.BandCount * 4;
        Buffer.BlockCopy(_rows, 0, _rows, stride, _rows.Length - stride);
        for (var band = 0; band < bands.Length; band++)
        {
            // 8 bits would make tall ribbons tick from pixel row to pixel row.
            var value = Math.Clamp(bands[band], 0, 1) * 255;
            var high = Math.Min(254, (int)value);
            _rows[band * 4 + 2] = (byte)high;
            _rows[band * 4 + 1] = (byte)Math.Round((value - high) * 255);
        }
        // The renderer may still be reading the previous rows. Waiting for it would hold up the whole
        // interface; the next step brings every row along anyway.
        if (!_spectrum.TryLock(TimeSpan.Zero)) return;
        try { _spectrum.WritePixels(new Int32Rect(0, 0, MusicPulse.BandCount, History), _rows, stride, 0); }
        finally { _spectrum.Unlock(); }
    }

    protected override void OnRender(DrawingContext drawingContext) =>
        drawingContext.DrawRectangle(_effect is null ? _still : Brushes.Black, null, new Rect(RenderSize));

    // Without the shader the cover's colours still fill the screen; they just stand still.
    private void UpdateStill()
    {
        if (IsLive) return;
        Color Dim(Vector3D c, double by) => ToColor(c * by);
        var brush = new LinearGradientBrush(
            [new(Dim(_to.First, .34), 0), new(Dim(_to.Second, .20), .55), new(Dim(_to.Third, .11), 1)],
            new Point(0, 0), new Point(1, 1));
        brush.Freeze();
        _still = brush;
        InvalidateVisual();
    }

    private (Vector3D First, Vector3D Second, Vector3D Third) Mixed() =>
        (_from.First + (_to.First - _from.First) * _mix, _from.Second + (_to.Second - _from.Second) * _mix,
            _from.Third + (_to.Third - _from.Third) * _mix);

    private static (Vector3D, Vector3D, Vector3D) Lights(CoverPalette p) => (ToVector(p.First), ToVector(p.Second), ToVector(p.Third));
    private static Vector3D ToVector(Color c) => new(c.R / 255d, c.G / 255d, c.B / 255d);
    private static Color ToColor(Vector3D v)
    {
        static byte B(double x) => (byte)Math.Clamp(x * 255, 0, 255);
        return Color.FromRgb(B(v.X), B(v.Y), B(v.Z));
    }
}
