using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Dextromethorphan.App.UI;

public enum PlaybackGlyphState
{
    Inactive = 0,
    Playing = 1,
    Paused = 2
}

/// <summary>
/// Record-level 3-bar playing / 2-bar paused indicator with a short one-shot
/// settling transition on state change and zero idle timers.
/// </summary>
public sealed class PlaybackStateGlyph : FrameworkElement
{
    private static readonly Geometry FrozenPlayingGeometry = CreatePlayingGeometry(1d);
    private static readonly Geometry FrozenPausedGeometry = CreatePausedGeometry(1d);

    public static readonly DependencyProperty StateProperty =
        DependencyProperty.Register(
            nameof(State),
            typeof(PlaybackGlyphState),
            typeof(PlaybackStateGlyph),
            new FrameworkPropertyMetadata(
                PlaybackGlyphState.Inactive,
                FrameworkPropertyMetadataOptions.AffectsRender,
                OnGlyphStateChanged));

    public static readonly DependencyProperty AnimationsEnabledProperty =
        DependencyProperty.Register(
            nameof(AnimationsEnabled),
            typeof(bool),
            typeof(PlaybackStateGlyph),
            new FrameworkPropertyMetadata(
                true,
                FrameworkPropertyMetadataOptions.AffectsRender,
                OnMotionPreferenceChanged));

    public static readonly DependencyProperty ForegroundProperty =
        DependencyProperty.Register(
            nameof(Foreground),
            typeof(Brush),
            typeof(PlaybackStateGlyph),
            new FrameworkPropertyMetadata(
                null,
                FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly DependencyProperty SettleProgressProperty =
        DependencyProperty.Register(
            nameof(SettleProgress),
            typeof(double),
            typeof(PlaybackStateGlyph),
            new FrameworkPropertyMetadata(
                1d,
                FrameworkPropertyMetadataOptions.AffectsRender));

    public PlaybackStateGlyph()
    {
        Width = 14;
        Height = 14;
        IsHitTestVisible = false;
        Focusable = false;
        SnapsToDevicePixels = true;
    }

    public PlaybackGlyphState State
    {
        get => (PlaybackGlyphState)GetValue(StateProperty);
        set => SetValue(StateProperty, value);
    }

    public bool AnimationsEnabled
    {
        get => (bool)GetValue(AnimationsEnabledProperty);
        set => SetValue(AnimationsEnabledProperty, value);
    }

    public Brush? Foreground
    {
        get => (Brush?)GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    private double SettleProgress
    {
        get => (double)GetValue(SettleProgressProperty);
        set => SetValue(SettleProgressProperty, value);
    }

    protected override HitTestResult? HitTestCore(PointHitTestParameters hitTestParameters) => null;

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        if (State == PlaybackGlyphState.Inactive) return;

        var width = ActualWidth > 0 ? ActualWidth : Width;
        var height = ActualHeight > 0 ? ActualHeight : Height;
        if (width <= 0 || height <= 0) return;

        var brush = ResolveBrush();
        var progress = ShouldAnimate() ? Math.Clamp(SettleProgress, 0.25, 1d) : 1d;

        Geometry geometry;
        if (progress >= 0.999)
        {
            geometry = State == PlaybackGlyphState.Playing
                ? FrozenPlayingGeometry
                : FrozenPausedGeometry;
        }
        else
        {
            geometry = State == PlaybackGlyphState.Playing
                ? CreatePlayingGeometry(progress)
                : CreatePausedGeometry(progress);
        }

        if (Math.Abs(width - 14d) > 0.1 || Math.Abs(height - 14d) > 0.1)
        {
            drawingContext.PushTransform(new ScaleTransform(width / 14d, height / 14d));
            drawingContext.DrawGeometry(brush, null, geometry);
            drawingContext.Pop();
        }
        else
        {
            drawingContext.DrawGeometry(brush, null, geometry);
        }
    }

    private Brush ResolveBrush()
    {
        if (Foreground is { } explicitBrush)
            return explicitBrush;

        if (State == PlaybackGlyphState.Playing)
            return TryFindResource("AccentBrush") as Brush ?? Brushes.MediumPurple;

        return SystemParameters.HighContrast
            ? TryFindResource("TextBrush") as Brush ?? SystemColors.WindowTextBrush
            : TryFindResource("TextMutedBrush") as Brush ?? Brushes.Gray;
    }

    private bool ShouldAnimate() =>
        MotionPolicy.IsEnabled(AnimationsEnabled) && !SystemParameters.HighContrast;

    private static void OnGlyphStateChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not PlaybackStateGlyph glyph) return;
        var next = (PlaybackGlyphState)e.NewValue;
        glyph.UpdateSettleTransition(next);
    }

    private static void OnMotionPreferenceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not PlaybackStateGlyph glyph) return;
        if (!glyph.ShouldAnimate())
            glyph.SnapToRest();
    }

    private void UpdateSettleTransition(PlaybackGlyphState next)
    {
        if (next == PlaybackGlyphState.Inactive || !IsLoaded || !ShouldAnimate())
        {
            SnapToRest();
            return;
        }

        var animation = new DoubleAnimation(0.25, 1d, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        };
        SettleProgress = 1d;
        BeginAnimation(SettleProgressProperty, animation, HandoffBehavior.SnapshotAndReplace);
    }

    private void SnapToRest()
    {
        BeginAnimation(SettleProgressProperty, null);
        SettleProgress = 1d;
    }

    // Normalized in a 14x14 coordinate box so resting states draw directly from
    // frozen shared geometries without per-render allocations.
    private static Geometry CreatePlayingGeometry(double settle)
    {
        var h1 = 6.5 * (0.45 + 0.55 * settle);
        var h2 = 11.0 * (0.35 + 0.65 * settle);
        var h3 = 8.2 * (0.50 + 0.50 * settle);

        var group = new GeometryGroup();
        group.Children.Add(new RectangleGeometry(new Rect(1.5, 12.5 - h1, 2.5, h1), 1.1, 1.1));
        group.Children.Add(new RectangleGeometry(new Rect(5.75, 12.5 - h2, 2.5, h2), 1.1, 1.1));
        group.Children.Add(new RectangleGeometry(new Rect(10.0, 12.5 - h3, 2.5, h3), 1.1, 1.1));
        group.Freeze();
        return group;
    }

    private static Geometry CreatePausedGeometry(double settle)
    {
        var barHeight = 9.0 + (1.0 - settle) * 1.5;
        var top = (14.0 - barHeight) / 2.0;

        var group = new GeometryGroup();
        group.Children.Add(new RectangleGeometry(new Rect(3.0, top, 2.8, barHeight), 1.1, 1.1));
        group.Children.Add(new RectangleGeometry(new Rect(8.2, top, 2.8, barHeight), 1.1, 1.1));
        group.Freeze();
        return group;
    }
}
