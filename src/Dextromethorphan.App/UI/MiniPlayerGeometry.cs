using System.Windows;

namespace Dextromethorphan.App.UI;

/// <summary>One real surface in shelf-relative DIPs, never an OS window or a transformed bitmap.</summary>
internal readonly record struct TransportPose(Rect Frame, double Mix);

internal static class MiniPlayerGeometry
{
    internal const double PreferredSide = 296;
    internal const double ReleaseTravel = 44;
    // Decay and ring over one settle clock: a damping ratio of .72, about 4% overshoot.
    private const double SettleDecay = 6.0;
    private const double SettleRing = 5.78;
    private const double Gutter = 12;

    internal static Rect Dock(Size stage)
    {
        var width = Math.Min(940, Math.Max(0, stage.Width - Math.Min(40, stage.Width / 4)));
        var height = Math.Min(94, stage.Height);
        return new((stage.Width - width) / 2, Math.Max(0, stage.Height - height - 18), width, height);
    }

    internal static Rect ClassicDock(Size stage) => new(0, 0, stage.Width, Math.Min(94, stage.Height));

    internal static double Side(Size stage) =>
        Math.Max(0, Math.Min(PreferredSide, Math.Min(stage.Width, stage.Height) - 2 * Padding(stage)));

    private static double Padding(Size stage) =>
        Math.Min(Gutter, Math.Min(stage.Width, stage.Height) / 10);

    internal static Rect Inside(Rect rect, Size stage)
    {
        var pad = Padding(stage);
        double width = Math.Clamp(rect.Width, 0, Math.Max(0, stage.Width - pad * 2));
        double height = Math.Clamp(rect.Height, 0, Math.Max(0, stage.Height - pad * 2));
        return new(Math.Clamp(rect.X, pad, Math.Max(pad, stage.Width - width - pad)),
            Math.Clamp(rect.Y, pad, Math.Max(pad, stage.Height - height - pad)), width, height);
    }

    // The grip is always at the center of the top edge, including during the pull.
    internal static Rect SquareAt(Size stage, Point grip)
    {
        var side = Side(stage);
        return Inside(new Rect(grip.X - side / 2, grip.Y, side, side), stage);
    }

    internal static Rect DefaultSquare(Size stage)
    {
        var dock = Dock(stage);
        return SquareAt(stage, new Point(dock.X + dock.Width / 2, dock.Bottom - Side(stage) - 42));
    }

    internal static bool PassedDragThreshold(Vector d) =>
        Math.Abs(d.X) >= Math.Max(5, SystemParameters.MinimumHorizontalDragDistance) ||
        Math.Abs(d.Y) >= Math.Max(5, SystemParameters.MinimumVerticalDragDistance);

    internal static bool ShouldDetach(Vector d) =>
        -d.Y >= ReleaseTravel && -d.Y >= .28 * Math.Abs(d.X);

    internal static TransportPose Pull(Size stage, TransportPose start, Vector d, bool motion)
    {
        var side = Side(stage);
        var origin = start.Frame;
        if (!motion)
            return ShouldDetach(d) ? new(SquareAt(stage, new(origin.X + origin.Width / 2 + d.X, origin.Y + d.Y)), 1) : start;
        var lift = Math.Max(0, -d.Y);
        var p = Math.Clamp(lift / Math.Max(56, side - origin.Height + 28), 0, 1);
        // Snap the two physical endpoints exactly. Apart from avoiding a fractional
        // resting edge, this means a fully pulled square needs no residual settle clock.
        if (p <= 0) return start;
        if (p >= 1) return new(SquareAt(stage, new(origin.X + origin.Width / 2 + d.X, origin.Y - lift)), 1);
        // Keep the grip under the finger. Only the outline bends, not the contents.
        var size = MaterialSize(stage, start, new(new Rect(0, 0, side, side), 1), p);
        var center = origin.X + origin.Width / 2 + d.X * p;
        return new(Inside(new Rect(new Point(center - size.Width / 2, origin.Y - lift), size), stage),
            Lerp(start.Mix, 1, p));
    }

    internal static TransportPose Drag(Size stage, TransportPose start, Point point, Vector d, Vector step, bool motion)
    {
        if (d.LengthSquared == 0) return start;
        var cx = start.Frame.X + start.Frame.Width / 2 + d.X;
        var top = start.Frame.Y + d.Y;
        var square = new TransportPose(SquareAt(stage, new(cx, top)), 1);
        if (!motion) return square;

        var dock = Dock(stage);
        var pad = Padding(stage);
        var travel = Math.Max(56, Side(stage) - dock.Height + 28);
        // The square moves freely until its bottom meets the shelf. Further downward
        // travel progressively spreads it into the actual bar, and pulling back undoes
        // the same shape. A horizontal edge fade keeps passing the dock mouth continuous.
        var edge = Math.Min(point.X - (dock.Left - 8), dock.Right + 8 - point.X);
        var inLane = Math.Clamp(edge / 24, 0, 1);
        var roomBelow = Math.Max(0, stage.Height - pad - start.Frame.Bottom);
        var pressureTravel = Math.Max(0, d.Y - roomBelow) * inLane;
        var pressure = Math.Clamp(pressureTravel / Math.Max(32, travel * start.Mix), 0, 1);
        if (pressure >= 1) return new(dock, 0);

        // A grip caught mid-settle starts with the outline actually on screen, even if
        // its committed mode is already "square". Ordinary free moves stay square.
        var freeTravel = new Vector(d.X, d.Y - pressureTravel).Length;
        var unwind = Math.Clamp(freeTravel / Math.Max(48, travel * (1 - start.Mix)), 0, 1);
        var freeSize = MaterialSize(stage, start, square, unwind);
        var freeMix = Lerp(start.Mix, 1, unwind);
        var tension = Math.Clamp((Math.Abs(step.X) - Math.Abs(step.Y)) * .09, -3.5, 3.5)
            * Math.Min(1, freeTravel / 12) * freeMix;
        var free = new TransportPose(new Rect(0, 0, Math.Max(0, freeSize.Width + tension),
            Math.Max(0, freeSize.Height - tension)), freeMix);
        var size = MaterialSize(stage, free, new(dock, 0), pressure);
        var lockIn = pressure * pressure * (3 - 2 * pressure);
        cx = Lerp(cx, dock.X + dock.Width / 2, lockIn);
        top = Math.Min(top, stage.Height - size.Height - Lerp(pad, stage.Height - dock.Bottom, pressure));
        return new(Inside(new Rect(new Point(cx - size.Width / 2, top), size), stage), freeMix * (1 - pressure));
    }

    internal static bool ShouldDock(Size stage, Rect start, Point point, Vector d)
    {
        var dock = Dock(stage);
        // A sideways move on the bottom edge is just a move. Offer the magnetic dock
        // only after deliberately pushing down into its band or past the lower stop.
        return d.Y >= 24 && point.X >= dock.Left - 8 && point.X <= dock.Right + 8 &&
               (start.Y + d.Y + Side(stage) >= stage.Height + 8 || point.Y >= dock.Top + 8);
    }

    /// <summary>Where a released square would coast to, so a flick carries and a careful drop stays put.</summary>
    internal static Vector Coast(Vector perMs)
    {
        const double slowest = .25, seconds = 165, farthest = 320;
        var speed = perMs.Length;
        if (!double.IsFinite(speed) || speed <= slowest) return default;
        return perMs / speed * Math.Min(farthest, (speed - slowest) * seconds);
    }

    private static double Lerp(double a, double b, double p) => a + (b - a) * p;

    // The original held pull necks in earlier than its height grows:
    // width(p) = lerp(dock, square, p + .65*p*(1-p)). Subdividing that same
    // quadratic between any two poses scales its bend by (endMix-startMix)^2.
    // Thus a partial release/reversal follows precisely the remaining contour;
    // any small residual free-drag stretch in the actual endpoints decays with it.
    private static Size MaterialSize(Size stage, TransportPose a, TransportPose b, double p)
    {
        var dm = b.Mix - a.Mix;
        var neck = .65 * (Dock(stage).Width - Side(stage)) * dm * dm * p * (1 - p);
        return new(Math.Max(0, Lerp(a.Frame.Width, b.Frame.Width, p) - neck),
            Lerp(a.Frame.Height, b.Frame.Height, p));
    }

    internal static TransportPose Settle(TransportPose a, TransportPose b, double t, Size stage, double tangent = 0)
    {
        if (t <= 0) return a;
        if (t >= 1) return b;
        // A real spring: it gathers speed from rest (or from a moving grip), passes the
        // destination by a few percent about halfway through this clock, then settles.
        var drive = SpringCurve.At(t, tangent, SettleDecay, SettleRing);
        var p = Math.Clamp(drive, 0, 1);
        var size = MaterialSize(stage, a, b, p);
        var from = a.Frame;
        var to = b.Frame;
        // The outline rebounds in layout; its text and icons are never stretched by it.
        var rebound = drive - p;
        var w = Math.Max(0, size.Width + Math.Clamp(to.Width - from.Width, -160, 160) * rebound);
        var h = Math.Max(0, size.Height + Math.Clamp(to.Height - from.Height, -160, 160) * rebound);
        // A thrown square may carry visibly past its spot. A morph keeps its feet.
        var carry = Math.Abs(b.Mix - a.Mix) < .001 ? 18d : 5d;
        static double Past(double distance, double limit) => limit * Math.Tanh(distance / limit);
        var dx = to.X + to.Width / 2 - from.X - from.Width / 2;
        var dy = to.Y + to.Height / 2 - from.Y - from.Height / 2;
        var cx = from.X + from.Width / 2 + dx * p + Past(dx * rebound, carry);
        var cy = from.Y + from.Height / 2 + dy * p + Past(dy * rebound, carry);
        return new(Inside(new(cx - w / 2, cy - h / 2, w, h), stage), Lerp(a.Mix, b.Mix, p));
    }
}
