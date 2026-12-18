using Dextromethorphan.Core.Models;

namespace Dextromethorphan.Infrastructure.Audio.Dsp;

/// <summary>Independent ramps on the same overlap clock (fractions, not samples).</summary>
internal sealed record SmartFadeEnvelope(double OutStart, double OutEnd, double InStart, double InEnd)
{
    public bool IsValid => 0 <= OutStart && OutStart < OutEnd && OutEnd <= 1
        && 0 <= InStart && InStart < InEnd && InEnd <= 1;

    // Smooth slopes at both ends; no window scans, allocations or decoder work in Read.
    public (double Outgoing, double Incoming) Gains(double t)
    {
        static double Ramp(double v) { v = Math.Clamp(v, 0, 1); return v * v * (3 - 2 * v); }
        return (1 - Ramp((t - OutStart) / (OutEnd - OutStart)), Ramp((t - InStart) / (InEnd - InStart)));
    }
}

/// <summary>
/// Dextro's boundary-only planner. Keep identifiable attacks apart, then place two
/// ramps around the handoff: a gentle ending or intro gets more room. It does
/// not estimate BPM, move beats, time-stretch, analyze vocals or rewrite audio.
/// </summary>
internal static class SmartFadePlanner
{
    internal static DynamicCrossfadePlan Plan(BoundaryEnvelope outgoing, BoundaryEnvelope incoming,
        double maximumSeconds, bool trimTrailing = false)
    {
        var maximum = double.IsFinite(maximumSeconds) ? Math.Clamp(maximumSeconds, 0, 10) : 0;
        var step = outgoing.WindowSeconds;
        var outRms = outgoing.TailDb; var outPeak = outgoing.TailPeakDb;
        var inRms = incoming.HeadDb; var inPeak = incoming.HeadPeakDb;
        if (!double.IsFinite(step) || step is < .01 or > .25 || Math.Abs(step - incoming.WindowSeconds) > 1e-8
            || !double.IsFinite(incoming.WindowSeconds) || !Valid(outgoing.DurationSeconds, outRms, outPeak)
            || !Valid(incoming.DurationSeconds, inRms, inPeak))
            return new(maximum, "Insufficient boundary measurements; using configured fixed fade");

        // No proved entrance/exit in the window: don't seek around an intentional rest.
        if (outPeak!.Max() < -65 || inPeak!.Max() < -65)
            return new(0, "Unbounded quiet passage; preserving the full boundary gaplessly");

        var trim = trimTrailing ? DynamicCrossfadePlanner.TrailingSilenceSeconds(outgoing) : 0;
        var lead = DynamicCrossfadePlanner.LeadingSilenceSeconds(incoming);
        var tailEnd = outRms.Length - Math.Clamp((int)Math.Round(trim / step), 0, outRms.Length - 1);
        var headStart = Math.Clamp((int)Math.Round(lead / step), 0, inRms.Length - 1);
        var limit = Math.Min(maximum, Math.Min(outgoing.DurationSeconds - trim, incoming.DurationSeconds - lead) / 4);
        var maxWindows = Math.Min(Math.Min(tailEnd, inRms.Length - headStart), (int)Math.Floor(limit / step + 1e-8));
        if (maxWindows < 2) return new(0, "Not enough playable audio for a shaped overlap");

        var tail = MarkForeground(outRms, outPeak!);
        var head = MarkForeground(inRms, inPeak!);
        // In each trial the *end* of the outgoing window is aligned to the end of
        // the overlap, but the incoming window always begins at the prepared cue.
        for (var n = maxWindows; n >= 2; n--)
        {
            var lastOut = 0; var firstIn = n; var collisions = 0; var run = 0; var longest = 0;
            for (var i = 0; i < n; i++)
            {
                var a = tail[tailEnd - n + i]; var b = head[headStart + i];
                if (a) lastOut = i + 1;
                if (b && firstIn == n) firstIn = i;
                if (a && b) { collisions++; longest = Math.Max(longest, ++run); }
                else run = 0;
            }
            if (collisions > n * .08 || longest * step > .12) continue;
            var seconds = n * step;
            var edge = Math.Min(.12 / seconds, .5);
            var pivot = Math.Clamp((lastOut + firstIn) / (2d * n), edge, 1 - edge);
            var room = 2 * Math.Min(pivot, 1 - pivot);
            var outWidth = room * (1 - .5 * lastOut / n);
            var inWidth = room * (.5 + .5 * firstIn / n);
            var spans = new SmartFadeEnvelope(
                Math.Max(0, pivot - outWidth / 2), Math.Min(1, pivot + outWidth / 2),
                Math.Max(0, pivot - inWidth / 2), Math.Min(1, pivot + inWidth / 2));
            return new(seconds, $"Independent ramps: out {outWidth * seconds:0.##}s, in {inWidth * seconds:0.##}s", trim, lead)
                { SmartEnvelope = spans };
        }

        // A long blend would superimpose two foreground parts, e.g. a snare on
        // a loud opening. Keep only a smooth splice, not a multisecond collision.
        return new(Math.Min(.12, maxWindows * step), "Both boundaries stay forward; short smooth handoff", trim, lead)
            { SmartEnvelope = new(0, 1, 0, 1) };
    }

    private static bool Valid(double duration, double[] rms, double[]? peaks) =>
        double.IsFinite(duration) && duration > 0 && rms.Length >= 2
        && peaks is not null && peaks.Length == rms.Length && rms.All(double.IsFinite) && peaks.All(double.IsFinite);

    private static bool[] MarkForeground(double[] rms, double[] peaks)
    {
        // Both a raised average level and a short loud attack matter. Dilation by
        // one analysis window stops little spaces between drum hits looking empty.
        static double Threshold(double[] db, double floor, double margin)
        {
            var sorted = db.Order().ToArray();
            return Math.Max(floor, sorted[(sorted.Length - 1) * 4 / 5] - margin);
        }
        var rmsGate = Threshold(rms, -33, 9);
        var peakGate = Threshold(peaks, -24, 7);
        var strong = new bool[rms.Length];
        for (var i = 0; i < strong.Length; i++)
            if (rms[i] >= rmsGate || peaks[i] >= peakGate)
            {
                strong[i] = true;
                if (i > 0) strong[i - 1] = true;
                if (i + 1 < strong.Length) strong[i + 1] = true;
            }
        return strong;
    }

    internal static bool PreserveBoundary(Track? a, Track? b)
    {
        if (a is null || b is null) return false;
        static bool Same(string? x, string? y) => string.Equals(x, y, StringComparison.OrdinalIgnoreCase);
        // Repeat One can stage a distinct queue occurrence of the exact same file.
        if (Same(a.EffectiveMediaPath, b.EffectiveMediaPath)
            && ((a.SegmentStart == b.SegmentStart && a.SegmentEnd == b.SegmentEnd)
                || (a.IsCueTrack && b.IsCueTrack && a.SegmentEnd == b.SegmentStart)))
            return true;
        if (string.IsNullOrWhiteSpace(a.Album) || Same(a.Album.Trim(), "Unknown album")
            || !Same(a.Album.Trim(), b.Album?.Trim()) || a.TrackNumber <= 0 || b.TrackNumber <= 0)
            return false;
        var discA = Math.Max(1, a.DiscNumber); var discB = Math.Max(1, b.DiscNumber);
        if (!(discA == discB && (long)a.TrackNumber + 1 == b.TrackNumber
            || (long)discA + 1 == discB && b.TrackNumber == 1)) return false;
        if (!string.IsNullOrWhiteSpace(a.AlbumArtist) && !string.IsNullOrWhiteSpace(b.AlbumArtist))
            return Same(a.AlbumArtist.Trim(), b.AlbumArtist.Trim());
        if (!string.IsNullOrWhiteSpace(a.Artist) && !Same(a.Artist.Trim(), "Unknown artist") && Same(a.Artist.Trim(), b.Artist?.Trim()))
            return true;
        // A same-folder compilation may have a different performer on each track.
        var folder = Path.GetDirectoryName(a.EffectiveMediaPath);
        return !string.IsNullOrWhiteSpace(folder) && Same(folder, Path.GetDirectoryName(b.EffectiveMediaPath));
    }
}
