using System.Collections.Concurrent;
using System.IO;
using Dextromethorphan.Core.Models;

namespace Dextromethorphan.App.ViewModels;

internal sealed class ArtworkResolutionState
{
    private readonly ConcurrentDictionary<string, string> _paths =
        new(StringComparer.OrdinalIgnoreCase);
    private volatile ArtworkMissCache _misses = new();

    // A probe already in flight keeps its old cache so a late miss cannot
    // suppress a cover that arrived while the file was being inspected.
    public ArtworkMissCache Misses => _misses;
    public void InvalidateMisses() => _misses = new ArtworkMissCache();

    public int Count => _paths.Count;
    public IEnumerable<string> Keys => _paths.Keys;

    // Playback presentation must not probe disk on the dispatcher. Resolution
    // validates the file through TryGet before reusing it for new work.
    public bool TryGetKnownPath(string trackPath, out string? artworkPath) =>
        _paths.TryGetValue(trackPath, out artworkPath);

    public bool TryGet(string trackPath, out string? artworkPath)
    {
        if (_paths.TryGetValue(trackPath, out var cached)
            && File.Exists(cached))
        {
            artworkPath = cached;
            return true;
        }

        _paths.TryRemove(trackPath, out _);
        artworkPath = null;
        return false;
    }

    public void Remember(string trackPath, string? artworkPath)
    {
        if (string.IsNullOrWhiteSpace(artworkPath))
        {
            _paths.TryRemove(trackPath, out _);
            return;
        }

        _paths[trackPath] = artworkPath;
    }

    public void Remove(string trackPath) => _paths.TryRemove(trackPath, out _);
    public void Clear()
    {
        _paths.Clear();
        InvalidateMisses();
    }
}

// Only collection browsing consults this cache. Playback and explicit repairs
// always get an opportunity to find artwork, even on a recently offline drive.
internal sealed class ArtworkMissCache
{
    internal const int Capacity = 512;
    internal const int LifetimeMilliseconds = 30_000;
    private readonly Dictionary<string, (DateTimeOffset Modified, long At)> _missing =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _order = new();

    public bool Contains(Track track, long now)
    {
        lock (_missing)
            return _missing.TryGetValue(track.EffectiveMediaPath, out var miss)
                && track.FileModifiedAt == miss.Modified
                && now - miss.At < LifetimeMilliseconds;
    }

    public void Remember(Track track, long now)
    {
        var key = track.EffectiveMediaPath;
        lock (_missing)
        {
            if (!_missing.ContainsKey(key))
            {
                if (_order.Count == Capacity) _missing.Remove(_order.Dequeue());
                _order.Enqueue(key);
            }
            _missing[key] = (track.FileModifiedAt, now);
        }
    }
}
