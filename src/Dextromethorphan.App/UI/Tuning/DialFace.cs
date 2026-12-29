using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace Dextromethorphan.App.UI.Tuning;

/// <summary>
/// Draws the knob: a scale around it, a lit arc from normal to the pointer, a grip that turns and
/// a dish with the number. It asks for frames only while something is still moving.
/// </summary>
internal sealed class DialFace : FrameworkElement
{
    internal const double DesignSize = 132, Knob = 47, Dish = 31;
    private const double Track = 55, HalfSweep = 135;

    private static readonly DependencyProperty AccentProperty = Ink(nameof(Accent), Brushes.CornflowerBlue);
    private static readonly DependencyProperty TextProperty = Ink(nameof(Text), Brushes.White);
    private static readonly DependencyProperty MutedProperty = Ink(nameof(Muted), Brushes.Gray);
    private static readonly DependencyProperty SurfaceProperty = Ink(nameof(Surface), Brushes.Black);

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
        SetResourceReference(SurfaceProperty, "SurfaceRaisedBrush");
        Unloaded += (_, _) => Sleep();
        IsVisibleChanged += (_, _) => { if (!IsVisible) Arrive(); };
    }

    private Brush Accent => (Brush)GetValue(AccentProperty);
    private Brush Text => (Brush)GetValue(TextProperty);
    private Brush Muted => (Brush)GetValue(MutedProperty);
    private Brush Surface => (Brush)GetValue(SurfaceProperty);
    internal bool Ring { get => _ring; set { _ring = value; InvalidateVisual(); } }
    internal bool HideNumber { get => _hideNumber; set { _hideNumber = value; InvalidateVisual(); } }
    internal double Pointer => _turn.Value;
    internal bool IsMoving => _awake;

    private static DependencyProperty Ink(string name, Brush fallback) => DependencyProperty.Register(
        name, typeof(Brush), typeof(DialFace), new FrameworkPropertyMetadata(fallback, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <param name="turn">Where the pointer belongs, or null while a hand is placing it.</param>
    internal void Show(DialKind kind, double value, double? turn, bool animated)
    {
        if (value != _value) _pop.Velocity += 2.2; // each new value gives a little kick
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
        Color accent = ColorOf(Accent), text = ColorOf(Text), muted = ColorOf(Muted), surface = ColorOf(Surface);
        var dark = surface.R * .3 + surface.G * .59 + surface.B * .11 < 128;
        var pointer = Math.Clamp(_turn.Value, -1.06, 1.06);

        DrawScale(dc, pointer, accent, muted);

        // The knob sinks a little when gripped.
        var size = 1 - .028 * _held;
        dc.DrawEllipse(Shade(dark ? .62 : .26), null, new Point(0, 6 - 2.5 * _held), Knob + 9, Knob + 9);
        dc.PushTransform(new ScaleTransform(size, size));
        var top = dark ? Mix(surface, Colors.White, .17) : Colors.White;
        var bottom = dark ? Mix(surface, Colors.Black, .30) : Mix(surface, Colors.Black, .13);
        dc.DrawEllipse(Falling(top, bottom), new Pen(Falling(White(dark ? .34 : .95), dark ? White(.03) : Black(.16)), 1), default, Knob, Knob);
        for (var i = 0; i < 48; i++)
        {
            // Grip: each groove catches the light from above as it passes the top.
            var angle = i * 7.5 + pointer * HalfSweep;
            var light = Math.Cos(angle * Math.PI / 180);
            var pen = Line(dark ? White(.07 + .17 * Math.Max(0, light)) : Black(.10 + .10 * Math.Max(0, -light)), 1.1);
            dc.DrawLine(pen, At(angle, Knob - 4.6), At(angle, Knob - 1.4));
        }
        dc.DrawEllipse(Falling(bottom, dark ? Mix(surface, Colors.White, .10) : top),
            new Pen(Falling(Black(dark ? .5 : .14), White(dark ? .13 : .9)), 1), default, Dish, Dish);
        var hand = pointer * HalfSweep;
        dc.DrawLine(Line(Alpha(accent, .28), 8), At(hand, Dish + 4.6), At(hand, Knob - 7.4));
        dc.DrawLine(Line(accent, 3.6), At(hand, Dish + 4.6), At(hand, Knob - 7.4));
        dc.Pop();

        if (_ring) dc.DrawEllipse(null, new Pen(new SolidColorBrush(accent), 1.5), default, Knob + 2, Knob + 2);
        if (!_hideNumber) DrawNumber(dc, text, muted);
        dc.Pop();
    }

    private void DrawScale(DrawingContext dc, double pointer, Color accent, Color muted)
    {
        dc.DrawGeometry(null, Line(Alpha(muted, .24), 3), Arc(-1, 1));
        if (Math.Abs(pointer) > .004)
        {
            var arc = Arc(Math.Min(0, pointer), Math.Max(0, pointer));
            dc.DrawGeometry(null, Line(Alpha(accent, .20 + .10 * _held), 8), arc);
            dc.DrawGeometry(null, Line(accent, 3), arc);
        }
        const int ticks = 24; // half semitones, or sixths of a doubling
        for (var i = 0; i <= ticks; i++)
        {
            var turn = i * 2d / ticks - 1;
            var major = _kind == DialKind.Pitch ? i % 2 == 0 : i % 6 == 0;
            var lit = turn * pointer > 0 && Math.Abs(turn) <= Math.Abs(pointer) + .004 || i == ticks / 2;
            // The scale rises towards the pointer as it goes by.
            var near = Math.Exp(-Math.Pow((turn - pointer) / .075, 2));
            var color = Mix(Alpha(muted, major ? .75 : .38), accent, Math.Max(lit ? .85 : 0, near));
            dc.DrawLine(Line(color, major ? 1.5 : 1), At(turn * HalfSweep, Track + 4), At(turn * HalfSweep, Track + (major ? 7.2 : 5.8) + 2.8 * near));
        }
        var ends = _kind == DialKind.Speed ? ("¼×", "4×") : ("−6", "+6");
        Write(dc, ends.Item1, 9.5, FontWeights.Normal, muted, At(-HalfSweep - 19, Track + 2));
        Write(dc, ends.Item2, 9.5, FontWeights.Normal, muted, At(HalfSweep + 19, Track + 2));
    }

    private void DrawNumber(DrawingContext dc, Color text, Color muted)
    {
        var pop = 1 + Math.Clamp(_pop.Value, -.06, .09);
        dc.PushTransform(new ScaleTransform(pop, pop));
        Write(dc, DialScale.Text(_kind, _value), 19, FontWeights.SemiBold, text, new Point(0, -4));
        dc.Pop();
        Write(dc, _kind == DialKind.Speed ? "speed" : "pitch", 10, FontWeights.Normal, muted, new Point(0, 12.5));
    }

    private void Write(DrawingContext dc, string text, double size, FontWeight weight, Color color, Point centre)
    {
        var words = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            new Typeface((FontFamily)GetValue(System.Windows.Documents.TextElement.FontFamilyProperty), FontStyles.Normal, weight, FontStretches.Normal),
            size, new SolidColorBrush(color), VisualTreeHelper.GetDpi(this).PixelsPerDip);
        dc.DrawText(words, new Point(centre.X - words.Width / 2, centre.Y - words.Height / 2));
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

    private static Brush Shade(double strength) => new RadialGradientBrush
    {
        GradientStops = [new(Black(strength), .72), new(Black(strength * .35), .88), new(Black(0), 1)]
    };
    private static Brush Falling(Color top, Color bottom) => new LinearGradientBrush(top, bottom, 90);
    private static Pen Line(Color color, double width) =>
        new(new SolidColorBrush(color), width) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
    private static Color White(double alpha) => Alpha(Colors.White, alpha);
    private static Color Black(double alpha) => Alpha(Colors.Black, alpha);
    private static Color Alpha(Color color, double alpha) => Color.FromArgb((byte)(color.A * Math.Clamp(alpha, 0, 1)), color.R, color.G, color.B);
    private static Color Mix(Color a, Color b, double share)
    {
        byte Of(byte x, byte y) => (byte)Math.Round(x + (y - x) * Math.Clamp(share, 0, 1));
        return Color.FromArgb(Of(a.A, b.A), Of(a.R, b.R), Of(a.G, b.G), Of(a.B, b.B));
    }
    // Theme surfaces may be translucent; a knob is solid.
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
