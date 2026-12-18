using Dextromethorphan.Core.Models;

namespace Dextromethorphan.Core.Playback;

public static class ReplayGainCalculator
{
    public static double GainDecibels(Track track, ReplayGainMode mode, double preampDb, bool preventClipping)
    {
        // Off bypasses both tag gain and ReplayGain preamp, even in PCM DSP.
        if (mode == ReplayGainMode.Off) return 0;
        var taggedGain = mode switch
        {
            ReplayGainMode.Track => track.ReplayGainTrackDb,
            ReplayGainMode.Album => track.ReplayGainAlbumDb ?? track.ReplayGainTrackDb,
            _ => null
        };
        var requested = (taggedGain is { } tag && double.IsFinite(tag) ? tag : 0)
            + (double.IsFinite(preampDb) ? preampDb : 0);
        if (!preventClipping || track.ReplayPeak is not > 0 || !double.IsFinite(track.ReplayPeak.Value)) return requested;
        var maximum = -20 * Math.Log10(track.ReplayPeak.Value);
        return Math.Min(requested, maximum);
    }

    public static double LinearGain(Track track, AudioPlaybackOptions options) =>
        Math.Pow(10, GainDecibels(track, options.ReplayGainMode, options.ReplayGainPreampDb, options.PreventClipping) / 20d);
}
