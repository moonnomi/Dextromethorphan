using System.Windows;

namespace Dextromethorphan.App.UI;

/// <summary>One real surface in shelf-relative DIPs, never an OS window or a transformed bitmap.</summary>
internal readonly record struct TransportPose(Rect Frame, double Mix);

internal static class MiniPlayerGeometry
{
    internal const double PreferredSide = 296;
    internal const double ReleaseTravel = 44;
    private const double Gutter = 12;

    internal static Rect Dock(Size stage)
    {
        var width = Math.Min(940, Math.Max(0, stage.Width - Math.Min(40, stage.Width / 4)));
        var height = Math.Min(94, stage.Height);
        return new((stage.Width - width) / 2, Math.Max(0, stage.Height - height - 18), width, height);
    }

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
        // First the wide bar necks in, then its bottom edge lifts clear of the shelf.
        var width = Lerp(origin.Width, side, p * (1.65 - .65 * p));
        var height = Lerp(origin.Height, side, p);
        var center = origin.X + origin.Width / 2 + d.X * p;
        return new(Inside(new Rect(center - width / 2, origin.Y - lift, width, height), stage),
            Lerp(start.Mix, 1, p));
    }

    internal static Rect Drag(Size stage, Rect start, Vector d, Vector step, bool motion)
    {
        var side = Side(stage);
        var tension = motion ? Math.Clamp((Math.Abs(step.X) - Math.Abs(step.Y)) * .09, -3.5, 3.5) : 0;
        var width = side + tension;
        return Inside(new Rect(start.X + start.Width / 2 + d.X - width / 2, start.Y + d.Y,
            width, side - tension), stage);
    }

    internal static bool ShouldDock(Size stage, Rect start, Point point, Vector d)
    {
        var dock = Dock(stage);
        // A sideways move on the bottom edge is just a move. Offer the magnetic dock
        // only after deliberately pushing down into its band or past the lower stop.
        return d.Y >= 24 && point.X >= dock.Left - 8 && point.X <= dock.Right + 8 &&
               (start.Y + d.Y + Side(stage) >= stage.Height + 8 || point.Y >= dock.Top + 8);
    }

    private static double Lerp(double a, double b, double p) => a + (b - a) * p;

    internal static TransportPose Settle(TransportPose a, TransportPose b, double t, Size stage)
    {
        if (t <= 0) return a;
        if (t >= 1) return b;
        // Position is critically quiet. Only the material's dimensions overshoot;
        // cap that excursion in DIPs, not a percentage of a potentially 940-DIP bar.
        var spring = 1 - Math.Exp(-8.7 * t) * (Math.Cos(10.8 * t) + 8.7 / 10.8 * Math.Sin(10.8 * t));
        static double SizeAt(double start, double end, double p) => p <= 1
            ? Lerp(start, end, p)
            : end + Math.Clamp(end - start, -160, 160) * (p - 1);
        var f = a.Frame; var dest = b.Frame;
        var p = 1 - Math.Pow(1 - t, 3);
        var w = Math.Max(0, SizeAt(f.Width, dest.Width, spring));
        var h = Math.Max(0, SizeAt(f.Height, dest.Height, spring));
        var cx = Lerp(f.X + f.Width / 2, dest.X + dest.Width / 2, p);
        var cy = Lerp(f.Y + f.Height / 2, dest.Y + dest.Height / 2, p);
        return new(Inside(new(cx - w / 2, cy - h / 2, w, h), stage), Lerp(a.Mix, b.Mix, Math.Clamp(spring, 0, 1)));
    }
}
