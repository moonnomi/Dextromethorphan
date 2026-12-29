using System.Windows;
using System.Windows.Media;

namespace Dextromethorphan.App.UI;

/// <summary>
/// Lightweight peak envelope rendered behind the seek slider when
/// <c>WaveformSeekBarEnabled</c> is turned on. Does zero layout, IO, or
/// decoding work when collapsed or when <see cref="Peaks"/> is null.
/// </summary>
public sealed class WaveformSeekBar : FrameworkElement
{
    public static readonly DependencyProperty PeaksProperty =
        DependencyProperty.Register(
            nameof(Peaks),
            typeof(float[]),
            typeof(WaveformSeekBar),
            new FrameworkPropertyMetadata(
                null,
                FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty PositionSecondsProperty =
        DependencyProperty.Register(
            nameof(PositionSeconds),
            typeof(double),
            typeof(WaveformSeekBar),
            new FrameworkPropertyMetadata(0d, OnPositionChanged));

    public static readonly DependencyProperty DurationSecondsProperty =
        DependencyProperty.Register(
            nameof(DurationSeconds),
            typeof(double),
            typeof(WaveformSeekBar),
            new FrameworkPropertyMetadata(
                0d,
                FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly DependencyProperty PlayedBrushProperty = DependencyProperty.Register(
        "PlayedBrush", typeof(Brush), typeof(WaveformSeekBar),
        new FrameworkPropertyMetadata(Brushes.MediumPurple, FrameworkPropertyMetadataOptions.AffectsRender));
    private static readonly DependencyProperty UnplayedBrushProperty = DependencyProperty.Register(
        "UnplayedBrush", typeof(Brush), typeof(WaveformSeekBar),
        new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));

    private float[]? _source;
    private Rect[] _bars = [];
    private Size _size;
    private int _played;

    private static void OnPositionChanged(DependencyObject owner, DependencyPropertyChangedEventArgs args)
    {
        var bar = (WaveformSeekBar)owner;
        if (bar.IsVisible && bar.Peaks is { Length: > 0 } &&
            PlayedCount(bar._bars.Length, (double)args.NewValue, bar.DurationSeconds) != bar._played)
            bar.InvalidateVisual();
    }

    // Match the original midpoint comparison exactly, including at fractional widths.
    internal static int PlayedCount(int count, double position, double duration)
    {
        var progress = duration > 0 ? Math.Clamp(position / duration, 0d, 1d) : 0;
        var low = 0;
        var high = count;
        while (low < high)
        {
            var mid = low + (high - low) / 2;
            if ((mid + .5) / count <= progress) low = mid + 1;
            else high = mid;
        }
        return low;
    }

    public WaveformSeekBar()
    {
        IsHitTestVisible = false;
        Focusable = false;
        SnapsToDevicePixels = true;
        SetResourceReference(PlayedBrushProperty, "AccentBrush");
        SetResourceReference(UnplayedBrushProperty, "TextMutedBrush");
        IsVisibleChanged += (_, args) => { if (args.NewValue is true) InvalidateVisual(); };
        Loaded += (_, _) => SystemParameters.StaticPropertyChanged += SystemSettingChanged;
        Unloaded += (_, _) => SystemParameters.StaticPropertyChanged -= SystemSettingChanged;
    }

    public float[]? Peaks
    {
        get => (float[]?)GetValue(PeaksProperty);
        set => SetValue(PeaksProperty, value);
    }

    public double PositionSeconds
    {
        get => (double)GetValue(PositionSecondsProperty);
        set => SetValue(PositionSecondsProperty, value);
    }

    public double DurationSeconds
    {
        get => (double)GetValue(DurationSecondsProperty);
        set => SetValue(DurationSecondsProperty, value);
    }

    protected override HitTestResult? HitTestCore(PointHitTestParameters hitTestParameters) => null;

    private void SystemSettingChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(SystemParameters.HighContrast)) InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        if (Peaks is not { Length: > 0 } peaks || ActualWidth <= 4 || ActualHeight <= 4)
        {
            _source = null;
            _bars = [];
            return;
        }

        if (!ReferenceEquals(peaks, _source) || RenderSize != _size)
        {
            _source = peaks;
            _size = RenderSize;
            var count = Math.Max(8, (int)Math.Floor(ActualWidth / 4));
            if (_bars.Length != count) _bars = new Rect[count];
            for (var i = 0; i < count; i++)
                _bars[i] = BarBounds(peaks, i, count, ActualWidth / count, ActualHeight);
        }
        _played = PlayedCount(_bars.Length, PositionSeconds, DurationSeconds);
        var highContrast = SystemParameters.HighContrast;
        var unplayed = (Brush)GetValue(UnplayedBrushProperty);
        var played = (Brush)GetValue(PlayedBrushProperty);
        drawingContext.PushOpacity(highContrast ? .6 : .24);
        for (var i = _played; i < _bars.Length; i++)
            drawingContext.DrawRoundedRectangle(unplayed, null, _bars[i], 1, 1);
        drawingContext.Pop();

        if (_played == 0) return;
        drawingContext.PushOpacity(highContrast ? 1 : .58);
        for (var i = 0; i < _played; i++)
            drawingContext.DrawRoundedRectangle(played, null, _bars[i], 1, 1);
        drawingContext.Pop();
    }

    private static Rect BarBounds(float[] peaks, int barIndex, int visibleBars, double pitch, double height)
    {
        const double barWidth = 2;
        var centerY = height / 2;
        var startSample = (int)((long)barIndex * peaks.Length / visibleBars);
        var endSample = Math.Max(startSample + 1, (int)((long)(barIndex + 1) * peaks.Length / visibleBars));
        var maxPeak = 0f;
        for (var s = startSample; s < endSample && s < peaks.Length; s++)
        {
            var val = peaks[s];
            if (val > maxPeak) maxPeak = val;
        }

        var barHeight = Math.Clamp(maxPeak * (height - 4), 2.0, height - 2);
        var x = Math.Round(barIndex * pitch + (pitch - barWidth) / 2.0);
        var y = Math.Round(centerY - barHeight / 2.0);
        return new Rect(x, y, barWidth, barHeight);
    }
}
