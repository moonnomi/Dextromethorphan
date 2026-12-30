using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace Dextromethorphan.App.UI.Tuning;

/// <summary>
/// Draws the dial as the app's sliders look, bent into a ring: a quiet track, a filled part from
/// normal to the thumb and the number in the middle. It asks for frames only while something moves.
/// </summary>
internal sealed class DialFace : FrameworkElement
{
    /// <summary>Within <see cref="Centre"/> lies the number; beyond <see cref="Rim"/> a click moves the thumb there.</summary>
    internal const double DesignSize = 132, Rim = 46, Centre = 36, NumberSize = 25;
    private const double Track = 56, HalfSweep = 135, Thickness = 5, Thumb = 7;

    private static readonly DependencyProperty AccentProperty = Ink(nameof(Accent), Brushes.CornflowerBlue);
    private static readonly DependencyProperty TextProperty = Ink(nameof(Text), Brushes.White);
    private static readonly DependencyProperty MutedProperty = Ink(nameof(Muted), Brushes.Gray);
    private static readonly StreamGeometry TrackArc = Arc(-1, 1);

    private readonly Label _number = new(), _caption = new();
    private Paint? _paint;

    private DialKind _kind;
    private double _value = 1, _target, _press, _held;
    private Spring _turn, _lift, _pop;
    private bool _animated, _awake, _ring, _hideNumber;
    private TimeSpan _time;

    internal DialFace()
    {
        IsHitTestVisible = false;
        SetResourceReference(AccentProperty, "AccentBrush");
        SetResourceReference(TextProperty, "TextBrush");
        SetResourceReference(MutedProperty, "TextMutedBrush");
        Unloaded += (_, _) => Sleep();
        IsVisibleChanged += (_, _) => { if (!IsVisible) Arrive(); };
    }

    private Brush Accent => (Brush)GetValue(AccentProperty);
    private Brush Text => (Brush)GetValue(TextProperty);
    private Brush Muted => (Brush)GetValue(MutedProperty);
    internal bool Ring { get => _ring; set { _ring = value; InvalidateVisual(); } }
    internal bool HideNumber { get => _hideNumber; set { _hideNumber = value; InvalidateVisual(); } }
    internal double Pointer => _turn.Value;
    internal bool IsMoving => _awake;

    private static DependencyProperty Ink(string name, Brush fallback) => DependencyProperty.Register(
        name, typeof(Brush), typeof(DialFace), new FrameworkPropertyMetadata(fallback, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <param name="turn">Where the pointer belongs, or null while a hand is placing it.</param>
    internal void Show(DialKind kind, double value, double? turn, bool animated)
    {
        if (value != _value) _pop.Velocity += 1.2; // each new value gives a little kick
        (_kind, _value, _animated) = (kind, value, animated);
        Point(turn ?? _target);
    }

    internal void Point(double turn)
    {
        _target = turn;
        if (_animated) Wake();
        else Arrive();
    }

    internal void Hold(bool held)
    {
        _press = held ? 1 : 0;
        if (_animated) Wake();
        else Arrive();
    }

    private void Arrive()
    {
        Sleep();
        _turn = new Spring { Value = _target };
        _lift = new Spring { Value = _held = _press };
        _pop = default;
        InvalidateVisual();
    }

    private void Wake()
    {
        InvalidateVisual();
        if (_awake) return;
        _awake = true;
        _time = TimeSpan.Zero;
        CompositionTarget.Rendering += Frame;
    }

    private void Sleep()
    {
        if (!_awake) return;
        _awake = false;
        CompositionTarget.Rendering -= Frame;
    }

    private void Frame(object? sender, EventArgs e)
    {
        var now = ((RenderingEventArgs)e).RenderingTime;
        if (now == _time) return;
        var seconds = _time == TimeSpan.Zero ? 1 / 120d : Math.Min(.05, (now - _time).TotalSeconds);
        _time = now;
        if (!Step(seconds)) Arrive();
    }

    /// <summary>Returns false once everything has come to rest.</summary>
    internal bool Step(double seconds)
    {
        // In the hand it follows closely; let go, it swings into its notch.
        if (_press > 0) _turn.Step(_target, seconds, 62, .7);
        else _turn.Step(_target, seconds, 24, .52);
        _lift.Step(_press, seconds, 26, .6);
        _pop.Step(0, seconds, 30, .45);
        _held = _lift.Value;
        InvalidateVisual();
        return !_turn.IsAtRest(_target, .0006) || !_lift.IsAtRest(_press, .004) || !_pop.IsAtRest(0, .002);
    }

    protected override void OnRender(DrawingContext dc)
    {
        var unit = Math.Min(ActualWidth, ActualHeight) / DesignSize;
        if (unit <= 0) return;
        dc.PushTransform(new MatrixTransform(unit, 0, 0, unit, ActualWidth / 2, ActualHeight / 2));
        Color accent = ColorOf(Accent), text = ColorOf(Text), muted = ColorOf(Muted);
        if (_paint is not { } paint || paint.Accent != accent || paint.Muted != muted) _paint = paint = new Paint(accent, muted);
        var pointer = Math.Clamp(_turn.Value, -1.06, 1.06);

        dc.DrawGeometry(null, paint.Rest, TrackArc);
        if (Math.Abs(pointer) > .004)
        {
            // Away from normal, a dot marks the way back.
            dc.PushOpacity(Math.Clamp(Math.Abs(pointer) * 8 - .4, 0, 1));
            dc.DrawEllipse(paint.Mark, null, At(0, Track - 9), 1.6, 1.6);
            dc.Pop();
            dc.DrawGeometry(null, paint.Filled, Arc(Math.Min(0, pointer), Math.Max(0, pointer)));
        }
        var thumb = Thumb + 1.4 * _held;
        dc.DrawEllipse(paint.Thumb, null, At(pointer * HalfSweep, Track), thumb, thumb);
        if (_ring) dc.DrawEllipse(null, paint.Focus, default, Track + 9, Track + 9);
        if (!_hideNumber) DrawNumber(dc, text, muted);
        dc.Pop();
    }

    private void DrawNumber(DrawingContext dc, Color text, Color muted)
    {
        var pop = 1 + Math.Clamp(_pop.Value, -.04, .05);
        dc.PushTransform(new ScaleTransform(pop, pop));
        Write(dc, _number, DialScale.Text(_kind, _value), NumberSize, FontWeights.SemiBold, text, new Point(0, -5));
        dc.Pop();
        Write(dc, _caption, _kind == DialKind.Speed ? "Speed" : "Pitch", 11, FontWeights.Normal, muted, new Point(0, 17));
    }

    // Keep a single vector drawing per label. The number can change on every input event.
    private sealed class Label
    {
        internal (string Text, FontFamily Family, CultureInfo Culture, double Dpi, Color Color) Key;
        internal DrawingGroup? Drawing;
    }

    private void Write(DrawingContext dc, Label label, string text, double size, FontWeight weight, Color color, Point centre)
    {
        var family = (FontFamily)GetValue(System.Windows.Documents.TextElement.FontFamilyProperty);
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var key = (text, family, CultureInfo.CurrentCulture, dpi, color);
        if (label.Drawing is null || !label.Key.Equals(key))
        {
            var words = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                new Typeface(family, FontStyles.Normal, weight, FontStretches.Normal), size, new SolidColorBrush(color), dpi);
            var drawing = new DrawingGroup();
            using (var context = drawing.Open())
                context.DrawText(words, new Point(centre.X - words.Width / 2, centre.Y - words.Height / 2));
            drawing.Freeze();
            label.Key = key;
            label.Drawing = drawing;
        }
        dc.DrawDrawing(label.Drawing);
    }

    private static Point At(double degrees, double radius)
    {
        var (sin, cos) = Math.SinCos(degrees * Math.PI / 180);
        return new Point(sin * radius, -cos * radius);
    }

    private static StreamGeometry Arc(double from, double to)
    {
        var arc = new StreamGeometry();
        using (var pen = arc.Open())
        {
            pen.BeginFigure(At(from * HalfSweep, Track), false, false);
            pen.ArcTo(At(to * HalfSweep, Track), new Size(Track, Track), 0, (to - from) * HalfSweep > 180, SweepDirection.Clockwise, true, false);
        }
        arc.Freeze();
        return arc;
    }

    private sealed class Paint
    {
        internal readonly Color Accent, Muted;
        internal readonly Brush Thumb, Mark;
        internal readonly Pen Rest, Filled, Focus;

        internal Paint(Color accent, Color muted)
        {
            (Accent, Muted) = (accent, muted);
            Thumb = new SolidColorBrush(accent);
            Mark = new SolidColorBrush(muted) { Opacity = .7 };
            Rest = Line(new SolidColorBrush(muted) { Opacity = .35 }, Thickness);
            Filled = Line(Thumb, Thickness);
            Focus = Line(new SolidColorBrush(accent) { Opacity = .6 }, 1);
            Thumb.Freeze();
            Mark.Freeze();
            Rest.Freeze();
            Filled.Freeze();
            Focus.Freeze();
        }

        private static Pen Line(Brush brush, double width) =>
            new(brush, width) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
    }

    // Theme colours may be translucent or a gradient; the ring sets its own strength.
    private static Color ColorOf(Brush brush)
    {
        var color = brush switch
        {
            SolidColorBrush solid => solid.Color,
            GradientBrush { GradientStops.Count: > 0 } gradient => gradient.GradientStops[0].Color,
            _ => Colors.Gray
        };
        color.A = 255;
        return color;
    }
}
