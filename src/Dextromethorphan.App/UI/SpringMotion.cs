using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Dextromethorphan.App.UI;

/// <summary>A damped spring solved exactly, so a dropped frame cannot make it explode or change its feel.</summary>
internal struct Spring
{
    internal double Value;
    internal double Velocity; // per second

    /// <param name="frequency">Undamped angular frequency, radians per second.</param>
    /// <param name="damping">Damping ratio below 1; lower rings for longer.</param>
    internal void Step(double target, double seconds, double frequency, double damping)
    {
        double decay = damping * frequency, ring = frequency * Math.Sqrt(1 - damping * damping);
        double x = Value - target, k = (Velocity + decay * x) / ring;
        double e = Math.Exp(-decay * seconds), cos = Math.Cos(ring * seconds), sin = Math.Sin(ring * seconds);
        Value = target + e * (x * cos + k * sin);
        Velocity = e * ((k * ring - decay * x) * cos - (x * ring + decay * k) * sin);
    }

    internal readonly bool IsAtRest(double target, double tolerance) =>
        Math.Abs(Value - target) < tolerance && Math.Abs(Velocity) < tolerance * 20;
}

/// <summary>
/// The player's body as jelly held by its top edge: it swells when held, and its bottom edge
/// follows late, overshoots and wobbles into place. It holds no timer; the owner steps it only
/// while something is moving.
/// </summary>
internal sealed class GlassInertia
{
    /// <summary>However violent the shake, the bottom edge stays within this share of the height.</summary>
    internal const double MaxLean = .27;
    private const double MaxStretch = .075;
    private const double Trail = .21; // how far behind a fast, steady drag, as a share of the height
    private Spring _lift;
    private Spring _stretch;
    private Spring _lean;

    internal double Lift => _lift.Value;
    internal double ScaleX { get; private set; } = 1;
    internal double ScaleY { get; private set; } = 1;
    /// <summary>How far the bottom edge sits to the right of the top, as a share of the height.</summary>
    internal double Lean { get; private set; }

    internal void Nudge(double velocity) => _lift.Velocity += velocity;

    /// <summary>Returns false once the body has come to rest at its target.</summary>
    internal bool Step(Vector velocity, bool held, double mix, double seconds)
    {
        seconds = Math.Clamp(seconds, 0, .05);
        double lift = held ? 1 : 0;
        // A sideways move widens it. A late bottom edge makes it taller on the way up and shorter
        // on the way down. The other axis gives way each time, so its volume is preserved.
        double pull = Math.Clamp((Math.Abs(velocity.X) + velocity.Y) / 26_000, -MaxStretch, MaxStretch);
        _lift.Step(lift, seconds, 19, .56);
        _stretch.Step(pull, seconds, 21, .42);
        double trail = -Trail * Math.Tanh(velocity.X / 1400); // moving right leaves the bottom on the left
        _lean.Step(trail, seconds, 14, .25);
        bool leaning = Math.Abs(trail) > .001 || !_lean.IsAtRest(0, .0008);
        if (!leaning) _lean = default; // upright again, exactly
        // The docked bar is firm; it softens as it becomes the square.
        Lean = MaxLean * Math.Tanh(_lean.Value / MaxLean) * mix;
        // The wide bar covers much more ground per percent than the square does.
        double swell = _lift.Value * (.010 + .024 * mix), squash = _stretch.Value * (.18 + .82 * mix);
        ScaleX = (1 + swell) * (1 + squash);
        ScaleY = (1 + swell) / (1 + squash);
        return leaning || Math.Abs(pull) > .0005 || !_lift.IsAtRest(lift, .004) || !_stretch.IsAtRest(0, .0004);
    }

    internal void Reset()
    {
        _lift = _stretch = _lean = default;
        ScaleX = ScaleY = 1;
        Lean = 0;
    }
}

/// <summary>
/// The sidebar's travelling lens as one droplet: it lifts off the rail, stretches with its own
/// speed, runs a few DIPs past the row and squashes back into it. A new destination mid-flight
/// bends the same motion; velocity is never discarded.
/// </summary>
internal sealed class RailFlight
{
    private const double Frequency = 19, MaxStretch = .26;
    private Spring _y;
    private Spring _stretch;
    private Spring _lift;
    private double _damping = .6;

    internal double Y => _y.Value;
    internal double Velocity => _y.Velocity;
    /// <summary>0 while set into the rail, about 1 while travelling or held.</summary>
    internal double Lift => _lift.Value;
    internal double ScaleY { get; private set; } = 1;
    internal double ScaleX { get; private set; } = 1;

    internal void Place(double y)
    {
        _y = new Spring { Value = y };
        _stretch = _lift = default;
        ScaleX = ScaleY = 1;
    }

    /// <summary>Choose damping so a one-row hop and a full-height jump both rebound by the same few DIPs.</summary>
    internal void Aim(double destination)
    {
        const double rebound = 5;
        var share = Math.Clamp(rebound / Math.Max(1, Math.Abs(destination - _y.Value)), .012, .13);
        var log = Math.Log(share);
        _damping = -log / Math.Sqrt(Math.PI * Math.PI + log * log);
    }

    /// <summary>The pointer owns the position; the body still reacts to how fast it is pulled.</summary>
    internal bool Hold(double y, double seconds)
    {
        seconds = Math.Clamp(seconds, .001, .05);
        // Smooth uneven pointer packets before they drive the shape (and the release).
        _y.Velocity += ((y - _y.Value) / seconds - _y.Velocity) * .45;
        _y.Value = y;
        return Shape(1, seconds) || Math.Abs(_y.Velocity) > 4;
    }

    /// <summary>Returns false once the lens is indistinguishable from the row it landed on.</summary>
    internal bool Fly(double destination, double seconds)
    {
        seconds = Math.Clamp(seconds, 0, .05);
        _y.Step(destination, seconds, Frequency, _damping);
        // Settle into the rail as it nears the row, not after it has stopped.
        var away = Math.Clamp(Math.Abs(_y.Value - destination) / 26, 0, 1);
        var moving = Shape(away, seconds);
        return !_y.IsAtRest(destination, .12) || moving;
    }

    private bool Shape(double lift, double seconds)
    {
        var pull = Math.Min(MaxStretch, Math.Abs(_y.Velocity) / 5200);
        _stretch.Step(pull, seconds, 30, .38);
        _lift.Step(lift, seconds, 24, .62);
        var stretch = Math.Clamp(_stretch.Value, -.16, MaxStretch);
        ScaleY = (1 + .05 * _lift.Value) * (1 + stretch);
        // The rail leaves 5 DIPs of air on each side; a squash may use it, never clip.
        ScaleX = Math.Clamp((1 + .02 * _lift.Value) / (1 + .42 * stretch), .84, 1.055);
        return !_stretch.IsAtRest(0, .0025) || !_lift.IsAtRest(lift, .006);
    }
}

/// <summary>An underdamped arrival for ordinary WPF animations: overshoots once, then settles.</summary>
internal sealed class SpringEase : EasingFunctionBase
{
    internal SpringEase() => EasingMode = EasingMode.EaseIn; // The curve below is already an arrival.
    protected override double EaseInCore(double t) => SpringCurve.At(t, 0, 7.2, 9.4);
    protected override Freezable CreateInstanceCore() => new SpringEase();
}

internal static class SpringCurve
{
    /// <summary>Step response over a unit clock. It lands exactly on 1 with no residual snap.</summary>
    internal static double At(double t, double launch, double decay, double ring)
    {
        if (t <= 0) return 0;
        if (t >= 1) return 1;
        double p = 1 - Math.Exp(-decay * t) * (Math.Cos(ring * t) + (decay - launch) / ring * Math.Sin(ring * t));
        double t3 = t * t * t;
        return p + (1 - p) * t3 * t3 * t3;
    }
}

/// <summary>Gives a native button a compressible feel without replacing its template or input.</summary>
internal static class PressSpring
{
    private static readonly SpringEase Release = Frozen(new SpringEase());
    private static readonly QuadraticEase Push = Frozen(new QuadraticEase { EasingMode = EasingMode.EaseOut });
    private static readonly DependencyProperty AttachedProperty =
        DependencyProperty.RegisterAttached("Attached", typeof(bool), typeof(PressSpring), new PropertyMetadata(false));

    /// <summary>Spring a transform from its displayed size, or a chosen one, back to a target.</summary>
    internal static void Pop(ScaleTransform scale, double target, double? from = null, int milliseconds = 560) =>
        Run(scale, from, target, milliseconds, Release);
    internal static void Squeeze(ScaleTransform scale, double target) => Run(scale, null, target, 110, Push);

    private static void Run(ScaleTransform scale, double? from, double target, int milliseconds, IEasingFunction ease)
    {
        var animation = new DoubleAnimation { From = from, To = target, Duration = TimeSpan.FromMilliseconds(milliseconds), EasingFunction = ease };
        animation.Freeze();
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, animation);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, animation);
    }

    internal static void Stop(ScaleTransform scale)
    {
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
    }

    internal static void Attach(System.Windows.Controls.Primitives.ButtonBase button, double hover, double pressed, Func<bool> motion)
    {
        if ((bool)button.GetValue(AttachedProperty)) return;
        button.SetValue(AttachedProperty, true);
        var scale = new ScaleTransform(1, 1);
        button.RenderTransform = scale;
        button.RenderTransformOrigin = new Point(.5, .5);

        void To(double target, int milliseconds, IEasingFunction ease)
        {
            if (motion()) Run(scale, null, target, milliseconds, ease);
            else Stop(scale);
        }
        double Rest() => button.IsMouseOver && button.IsEnabled ? hover : 1;

        button.MouseEnter += (_, _) => { if (Mouse.LeftButton != MouseButtonState.Pressed) To(hover, 420, Release); };
        button.MouseLeave += (_, _) => { if (!button.IsMouseCaptured) To(1, 420, Release); };
        button.PreviewMouseLeftButtonDown += (_, _) => To(pressed, 110, Push);
        // Capture ends for a click, a cancelled drag and a lost window alike.
        button.LostMouseCapture += (_, e) => { if (ReferenceEquals(e.OriginalSource, button)) To(Rest(), 560, Release); };
        button.IsEnabledChanged += (_, _) => To(Rest(), 420, Release);
    }

    private static T Frozen<T>(T value) where T : Freezable
    {
        value.Freeze();
        return value;
    }
}
