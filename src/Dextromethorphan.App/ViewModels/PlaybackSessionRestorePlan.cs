using Dextromethorphan.Core.Models;

namespace Dextromethorphan.App.ViewModels;

/// <summary>Remaps saved queue positions before deleting missing library rows; paths alone cannot identify duplicate occurrences.</summary>
internal sealed record PlaybackSessionRestorePlan(
    IReadOnlyList<Track> Tracks, int CurrentIndex, double PositionSeconds, IReadOnlyList<int>? UpcomingIndices)
{
    public static PlaybackSessionRestorePlan Build(PlaybackSessionSettings session, IReadOnlyDictionary<string, Track> byPath)
    {
        var tracks = new List<Track>(session.QueuePaths.Count);
        var remap = new int[session.QueuePaths.Count];
        var selected = Math.Clamp(session.CurrentIndex, 0, Math.Max(0, remap.Length - 1));
        var nextSurvivor = -1;
        for (var i = 0; i < remap.Length; i++)
        {
            if (!byPath.TryGetValue(session.QueuePaths[i], out var track)) { remap[i] = -1; continue; }
            remap[i] = tracks.Count;
            if (i >= selected && nextSurvivor < 0) nextSurvivor = tracks.Count;
            tracks.Add(track);
        }
        var original = remap.Length == 0 ? -1 : remap[selected];
        var current = original >= 0 ? original : nextSurvivor >= 0 ? nextSurvivor : tracks.Count - 1;
        var position = original >= 0 && double.IsFinite(session.PositionSeconds)
            && session.PositionSeconds > 0 && session.PositionSeconds < tracks[original].Duration.TotalSeconds
            ? session.PositionSeconds : 0;
        var upcoming = session.ShuffleUpcomingIndices?.Where(i => (uint)i < (uint)remap.Length && remap[i] >= 0)
            .Select(i => remap[i]).ToArray();
        return new(tracks, current, position, upcoming);
    }
}
