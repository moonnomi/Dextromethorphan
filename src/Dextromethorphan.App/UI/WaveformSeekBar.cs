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
            new FrameworkPropertyMetadata(
                0d,
                FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty DurationSecondsProperty =
        DependencyProperty.Register(
            nameof(DurationSeconds),
            typeof(double),
            typeof(WaveformSeekBar),
            new FrameworkPropertyMetadata(
                0d,
                FrameworkPropertyMetadataOptions.AffectsRender));

    public WaveformSeekBar()
    {
        IsHitTestVisible = false;
        Focusable = false;
        SnapsToDevicePixels = true;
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

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        if (Peaks is not { Length: > 0 } peaks || ActualWidth <= 4 || ActualHeight <= 4)
            return;

        var width = ActualWidth;
        var height = ActualHeight;
        var centerY = height / 2.0;
        var progress = DurationSeconds > 0
            ? Math.Clamp(PositionSeconds / DurationSeconds, 0d, 1d)
            : 0d;

        const double barStep = 4.0;
        const double barWidth = 2.0;
        var visibleBars = Math.Max(8, (int)Math.Floor(width / barStep));
        var pitch = width / visibleBars;

        var playedBrush = TryFindResource("AccentBrush") as Brush ?? Brushes.MediumPurple;
        var unplayedBrush = TryFindResource("TextMutedBrush") as Brush ?? Brushes.Gray;
        var highContrast = SystemParameters.HighContrast;

        drawingContext.PushOpacity(highContrast ? 0.6 : 0.24);
        var unplayedCutoffIndex = -1;
        for (var i = 0; i < visibleBars; i++)
        {
            var fraction = (i + 0.5) / visibleBars;
            if (fraction <= progress)
            {
                unplayedCutoffIndex = i;
                continue;
            }
            DrawBar(drawingContext, unplayedBrush, peaks, i, visibleBars, pitch, barWidth, height, centerY);
        }
        drawingContext.Pop();

        if (unplayedCutoffIndex >= 0)
        {
            drawingContext.PushOpacity(highContrast ? 1.0 : 0.58);
            for (var i = 0; i <= unplayedCutoffIndex; i++)
                DrawBar(drawingContext, playedBrush, peaks, i, visibleBars, pitch, barWidth, height, centerY);
            drawingContext.Pop();
        }
    }

    private static void DrawBar(
        DrawingContext drawingContext,
        Brush brush,
        float[] peaks,
        int barIndex,
        int visibleBars,
        double pitch,
        double barWidth,
        double height,
        double centerY)
    {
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
        drawingContext.DrawRoundedRectangle(brush, null, new Rect(x, y, barWidth, barHeight), 1.0, 1.0);
    }
}
