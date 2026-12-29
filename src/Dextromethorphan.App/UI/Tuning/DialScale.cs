using System.Globalization;
using Dextromethorphan.Core.Models;

namespace Dextromethorphan.App.UI.Tuning;

public enum DialKind { Speed, Pitch }

/// <summary>
/// What a dial's positions mean. A turn runs from -1 at the left stop through 0, the normal
/// setting at the top, to 1 at the right stop.
/// </summary>
internal static class DialScale
{
    private static readonly double[] SpeedStops = [.25, .5, .75, 1, 1.25, 1.5, 2, 3, 4];

    internal static double Normal(DialKind kind) => kind == DialKind.Speed ? 1 : 0;
    internal static double Lowest(DialKind kind) => kind == DialKind.Speed ? TuningRange.SlowestSpeed : -TuningRange.Semitones;
    internal static double Highest(DialKind kind) => kind == DialKind.Speed ? TuningRange.FastestSpeed : TuningRange.Semitones;
    internal static double Clamp(DialKind kind, double value) =>
        kind == DialKind.Speed ? TuningRange.Speed(value) : TuningRange.Pitch(value);

    // Twice as fast is as far from normal as half as fast.
    internal static double TurnOf(DialKind kind, double value) =>
        kind == DialKind.Speed ? Math.Log(Clamp(kind, value), TuningRange.FastestSpeed) : value / TuningRange.Semitones;
    private static double ValueAt(DialKind kind, double turn) =>
        kind == DialKind.Speed ? Math.Pow(TuningRange.FastestSpeed, turn) : turn * TuningRange.Semitones;

    /// <summary>
    /// The value under the hand and where the pointer shows it. In a notch the pointer hangs
    /// back, then jumps to the next one.
    /// </summary>
    internal static (double Value, double Pointer) Feel(DialKind kind, double hand, bool fine)
    {
        hand = Math.Clamp(hand, -1, 1);
        var free = ValueAt(kind, hand);
        if (kind == DialKind.Pitch)
        {
            if (fine) return (Round(free * 20) / 20, hand);
            var note = Round(free);
            var pull = (free - note) * 2; // -1..1 between the two halfway points
            var hang = .4 * Math.Sign(pull) * Math.Pow(Math.Abs(pull), 2.2);
            return (note, Math.Clamp((note + hang) / TuningRange.Semitones, -1, 1));
        }
        if (!fine)
            foreach (var stop in SpeedStops)
            {
                var off = hand - TurnOf(kind, stop);
                if (Math.Abs(off) < (stop == 1 ? .018 : .010)) return (stop, TurnOf(kind, stop) + off * .3);
            }
        return (Clamp(kind, Round(free * 100) / 100), hand);
    }

    /// <summary>One press of a button or notch of the wheel; lands on even steps from anywhere.</summary>
    internal static double Step(DialKind kind, double value, int direction, bool fine)
    {
        var size = kind == DialKind.Speed ? fine ? .01 : .05 : fine ? .1 : 1;
        var steps = value / size;
        steps = direction > 0 ? Math.Floor(steps + 1e-6) + direction : Math.Ceiling(steps - 1e-6) + direction;
        return Clamp(kind, Round(steps * size * 100) / 100);
    }

    internal static string Text(DialKind kind, double value) => kind == DialKind.Speed
        ? value.ToString("0.00", CultureInfo.CurrentCulture) + "×"
        : value.ToString("+0.##;−0.##;0", CultureInfo.CurrentCulture);

    internal static string Describe(DialKind kind, double value)
    {
        if (kind == DialKind.Speed)
        {
            var percent = (int)Round((value - 1) * 100);
            return percent == 0 ? "Normal speed" : $"{Math.Abs(percent)}% {(percent > 0 ? "faster" : "slower")}";
        }
        var size = Math.Abs(value);
        return size < .005 ? "Original pitch"
            : $"{size.ToString("0.##", CultureInfo.CurrentCulture)} semitone{(Math.Abs(size - 1) < .005 ? "" : "s")} {(value > 0 ? "up" : "down")}";
    }

    /// <summary>Reads what people type: 1.25, 1,25, 1.25x, 125% or +2 st.</summary>
    internal static bool TryRead(DialKind kind, string text, out double value)
    {
        text = text.Trim().Replace('−', '-').Replace(',', '.');
        var percent = kind == DialKind.Speed && text.EndsWith('%');
        text = text.TrimEnd('%', 'x', 'X', '×', 's', 't', ' ');
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) || !double.IsFinite(value)) return false;
        value = Clamp(kind, Round((percent ? value / 100 : value) * 100) / 100);
        return true;
    }

    private static double Round(double value) => Math.Round(value, MidpointRounding.AwayFromZero);
}
