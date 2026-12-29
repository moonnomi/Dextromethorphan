using System.Runtime.InteropServices;
using Dextromethorphan.Core.Abstractions;
using Dextromethorphan.Core.Models;

namespace Dextromethorphan.Core.Playback;

public sealed class PlaybackQueue : IPlaybackQueue
{
    private readonly List<QueueEntry> _items = [];
    private readonly Dictionary<Guid, int> _indexById = [];
    private readonly Stack<QueueState> _undo = [];
    private readonly Stack<QueueState> _redo = [];
    private readonly Random _random = new();
    private readonly List<Guid> _shuffleDeck = [];
    private readonly List<Guid> _playHistory = [];
    // Only used at an exhausted shuffled Repeat All boundary. Peeking must not consume or reshuffle.
    private Guid? _shuffleWrapFirst;
    private int _currentIndex = -1;
    private bool _shuffle;
    private RepeatMode _repeatMode;

    public Guid SessionOrderId { get; private set; } = Guid.NewGuid();
    public IReadOnlyList<QueueEntry> Items => _items;
    public IReadOnlyList<QueueEntry> PlaybackOrder
    {
        get
        {
            if (_items.Count == 0) return [];
            if (!Shuffle) return _currentIndex < 0 ? [.. _items] : [.. _items.Skip(_currentIndex)];

            var ordered = new List<QueueEntry>(_shuffleDeck.Count + 1);
            var seen = new HashSet<Guid>(_shuffleDeck.Count + 1);
            if (CurrentId() is { } currentId
                && TryGetEntry(currentId, out var current))
            {
                ordered.Add(current);
                seen.Add(currentId);
            }
            foreach (var id in _shuffleDeck)
                if (seen.Add(id) && TryGetEntry(id, out var item))
                    ordered.Add(item);
            return ordered;
        }
    }
    public IReadOnlyList<QueueEntry> TimelineOrder
    {
        get
        {
            if (_items.Count == 0) return [];
            if (!Shuffle) return [.. _items];

            // A repeated visit may be both in the old history and in the next cycle.
            // Keep actual upcoming occurrences below the cursor, never in the played section.
            var currentId = CurrentId();
            var placed = _shuffleDeck.ToHashSet();
            if (currentId is { } id) placed.Add(id);
            var played = new List<QueueEntry>();
            for (var index = _playHistory.Count - 1; index >= 0; index--)
                if (TryGetEntry(_playHistory[index], out var entry) && placed.Add(entry.Id))
                    played.Add(entry);

            var ordered = new List<QueueEntry>(_items.Count);
            // Older sessions may have saved the remaining deck without their visit history.
            foreach (var item in _items)
                if (placed.Add(item.Id)) ordered.Add(item);
            for (var index = played.Count - 1; index >= 0; index--)
                ordered.Add(played[index]);
            if (CurrentEntry is { } playing) ordered.Add(playing);
            foreach (var upcomingId in _shuffleDeck)
                if (TryGetEntry(upcomingId, out var entry)) ordered.Add(entry);
            return ordered;
        }
    }
    public int CurrentIndex => _currentIndex;
    public Guid? CurrentEntryId => CurrentId();
    public QueueEntry? CurrentEntry => _currentIndex >= 0 && _currentIndex < _items.Count ? _items[_currentIndex] : null;
    public int PlaybackCount
    {
        get
        {
            if (_items.Count == 0) return 0;
            if (!Shuffle) return _currentIndex < 0 ? _items.Count : _items.Count - _currentIndex;
            return (CurrentId() is not null ? 1 : 0) + _shuffleDeck.Count;
        }
    }
    public int UpcomingCount
    {
        get
        {
            if (_items.Count == 0) return 0;
            if (Shuffle) return _shuffleDeck.Count;
            return _currentIndex < 0 ? _items.Count : Math.Max(0, _items.Count - _currentIndex - 1);
        }
    }
    public bool HasNext => PlaybackCount > 1 || (RepeatMode == RepeatMode.All && _items.Count > 1);
    public bool HasPrevious => _playHistory.Count > 0 || _currentIndex > 0 || (RepeatMode == RepeatMode.All && _items.Count > 1);

    public RepeatMode RepeatMode
    {
        get => _repeatMode;
        set
        {
            if (_repeatMode == value) return;
            _repeatMode = value;
            var currentId = CurrentId();
            OnChanged(QueueChangeKind.RepeatChanged, normalizeShuffle: false, currentId, currentId);
        }
    }

    public bool Shuffle
    {
        get => _shuffle;
        set
        {
            if (_shuffle == value) return;
            _shuffle = value;
            if (_shuffle) RebuildShuffleDeck();
            else _shuffleDeck.Clear();
            var currentId = CurrentId();
            OnChanged(QueueChangeKind.ShuffleChanged, normalizeShuffle: false, currentId, currentId);
        }
    }

    public IReadOnlyList<string> ShuffleUpcomingPaths
    {
        get
        {
            if (_shuffleDeck.Count == 0) return [];
            var paths = new List<string>(_shuffleDeck.Count);
            foreach (var id in _shuffleDeck)
                if (TryGetEntry(id, out var item)) paths.Add(item.Track.Path);
            return paths;
        }
    }

    public IReadOnlyList<int> ShuffleUpcomingIndices =>
        _shuffleDeck.Select(id => _indexById[id]).ToArray();

    public List<int> CaptureShuffleIndices()
    {
        var result = new List<int>(_shuffleDeck.Count);
        foreach (var id in _shuffleDeck) result.Add(_indexById[id]);
        return result;
    }

    public Track? Current => _currentIndex >= 0 && _currentIndex < _items.Count ? _items[_currentIndex].Track : null;
    public event EventHandler? Changed;
    public event EventHandler<QueueChangedEventArgs>? QueueChanged;

    public QueueEntry? PeekNextEntry()
    {
        if (_items.Count == 0) return null;
        if (!Shuffle)
        {
            if (_currentIndex < 0) return _items.Count > 1 ? _items[1] : null;
            return _currentIndex + 1 < _items.Count ? _items[_currentIndex + 1] : null;
        }

        if (CurrentId() is not null)
            return _shuffleDeck.Count > 0 && TryGetEntry(_shuffleDeck[0], out var next) ? next : null;

        return _shuffleDeck.Count > 1 && TryGetEntry(_shuffleDeck[1], out var second) ? second : null;
    }

    // Unlike the displayed upcoming list, automatic playback obeys Repeat One and wraparound.
    public QueueEntry? PeekSuccessor(bool manual = false)
    {
        if (CurrentEntry is not { } current) return null;
        if (!manual && RepeatMode == RepeatMode.One) return current;
        if (PeekNextEntry() is { } next) return next;
        if (RepeatMode != RepeatMode.All) return null;
        if (!Shuffle || _items.Count == 1) return _items[0];
        if (_shuffleWrapFirst is { } saved && saved != current.Id && TryGetEntry(saved, out var chosen)) return chosen;
        var pick = _random.Next(_items.Count - 1);
        var candidate = _items[pick >= _currentIndex ? pick + 1 : pick];
        _shuffleWrapFirst = candidate.Id;
        return candidate;
    }

    public QueueEntry? GetEntry(Guid id) =>
        TryGetEntry(id, out var entry) ? entry : null;

    public int IndexOf(Guid id) =>
        _indexById.TryGetValue(id, out var index) ? index : -1;

    public Track? Select(Guid id)
    {
        if (!_indexById.TryGetValue(id, out var index)) return null;
        var previousIndex = _currentIndex;
        var previousId = CurrentId();
        if (previousId is { } previous && previous != id) _playHistory.Add(previous);
        _currentIndex = index;
        _shuffleDeck.Remove(id);
        NormalizePlayingFlag(previousIndex);
        OnChanged(QueueChangeKind.Select, normalizeShuffle: false, previousId, id);
        return Current;
    }

    public void Replace(IEnumerable<Track> tracks, int startIndex = 0)
    {
        var previousId = CurrentId();
        SaveUndo();
        _items.Clear();
        _indexById.Clear();
        foreach (var track in tracks)
        {
            var entry = CreateEntry(track);
            _indexById[entry.Id] = _items.Count;
            _items.Add(entry);
        }
        _currentIndex = _items.Count == 0 ? -1 : Math.Clamp(startIndex, 0, _items.Count - 1);
        _playHistory.Clear();
        if (Shuffle) RebuildShuffleDeck();
        else _shuffleDeck.Clear();
        NormalizePlayingFlag();
        var kind = _items.Count == 0 ? QueueChangeKind.Clear : QueueChangeKind.Replace;
        OnChanged(kind, normalizeShuffle: false, previousId, CurrentId());
    }

    public void Add(IEnumerable<Track> tracks)
    {
        var additions = tracks.Select(CreateEntry).ToList();
        if (additions.Count == 0) return;
        SaveUndo();
        var previousIndex = _currentIndex;
        var previousId = CurrentId();
        var startIndex = _items.Count;
        _items.AddRange(additions);
        for (var i = 0; i < additions.Count; i++)
            _indexById[additions[i].Id] = startIndex + i;
        var promotedFirst = previousIndex < 0;
        if (promotedFirst) _currentIndex = 0;
        if (Shuffle)
        {
            for (var i = promotedFirst ? 1 : 0; i < additions.Count; i++)
                _shuffleDeck.Add(additions[i].Id);
        }
        NormalizePlayingFlag(previousIndex);
        var addedIds = additions.Select(item => item.Id).ToArray();
        OnChanged(QueueChangeKind.Insert, normalizeShuffle: false, previousId, CurrentId(), addedIds);
    }

    public void InsertAtPlaybackIndex(IEnumerable<Track> tracks, int playbackIndex)
    {
        var additions = tracks.Select(CreateEntry).ToList();
        if (additions.Count == 0) return;
        var previousId = CurrentId();

        // A queue without a current item needs the first inserted track to
        // become the current item, just like Add does.
        if (_items.Count == 0)
        {
            SaveUndo();
            _items.AddRange(additions);
            RebuildIndexById();
            _currentIndex = 0;
            if (Shuffle) _shuffleDeck.AddRange(additions.Skip(1).Select(item => item.Id));
            NormalizePlayingFlag();
            OnChanged(QueueChangeKind.Insert, normalizeShuffle: false, previousId, CurrentId(), additions.Select(item => item.Id).ToArray());
            return;
        }

        SaveUndo();
        var currentId = CurrentId();
        if (_currentIndex < 0) _currentIndex = 0;

        if (Shuffle)
        {
            var startIndex = _items.Count;
            _items.AddRange(additions);
            for (var i = 0; i < additions.Count; i++)
                _indexById[additions[i].Id] = startIndex + i;
            var insertion = Math.Clamp(playbackIndex - 1, 0, _shuffleDeck.Count);
            _shuffleDeck.InsertRange(insertion, additions.Select(item => item.Id));
        }
        else
        {
            var prefixLength = Math.Clamp(_currentIndex + 1, 0, _items.Count);
            var futureCount = _items.Count - prefixLength;
            var insertion = Math.Clamp(playbackIndex - 1, 0, futureCount);
            _items.InsertRange(prefixLength + insertion, additions);
            RebuildIndexById();
        }

        RestoreCurrent(currentId);
        OnChanged(QueueChangeKind.Insert, normalizeShuffle: true, previousId, CurrentId(), additions.Select(item => item.Id).ToArray());
    }

    public void PlayNext(IEnumerable<Track> tracks)
    {
        var additions = tracks.Select(CreateEntry).ToList();
        if (additions.Count == 0) return;
        SaveUndo();
        var previousId = CurrentId();
        var wasEmpty = _currentIndex < 0;
        _items.InsertRange(Math.Max(0, _currentIndex + 1), additions);
        RebuildIndexById();
        if (_currentIndex < 0) _currentIndex = 0;
        if (Shuffle) _shuffleDeck.InsertRange(0, additions.Skip(wasEmpty ? 1 : 0).Select(item => item.Id));
        NormalizePlayingFlag();
        OnChanged(QueueChangeKind.Insert, normalizeShuffle: false, previousId, CurrentId(), additions.Select(item => item.Id).ToArray());
    }

    public int ScheduleTracksNext(IEnumerable<Track> tracks)
    {
        // Reuse the earliest matching future occurrence before considering played rows.
        // Duplicate paths can intentionally exist in a loaded playlist; don't collapse those.
        var current = CurrentId();
        var byPath = new Dictionary<string, QueueEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in PlaybackOrder)
            if (entry.Id != current) byPath.TryAdd(entry.Track.Path, entry);
        foreach (var entry in _items)
            if (entry.Id != current) byPath.TryAdd(entry.Track.Path, entry);

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var requested = new List<QueueEntry>();
        foreach (var track in tracks)
        {
            if (!seen.Add(track.Path)) continue;
            if (byPath.TryGetValue(track.Path, out var existing))
                requested.Add(existing);
            else if (!string.Equals(Current?.Path, track.Path, StringComparison.OrdinalIgnoreCase))
                requested.Add(CreateEntry(track));
        }

        PlaceNext(requested);
        return requested.Count;
    }

    public void MoveToPlayNext(Guid id)
    {
        if (id == CurrentId() || !TryGetEntry(id, out var entry)) return;
        PlaceNext([entry]);
    }

    private void PlaceNext(IReadOnlyList<QueueEntry> requested)
    {
        if (requested.Count == 0) return;
        var current = CurrentId();
        var upcoming = PlaybackOrder;
        var start = current is null ? 0 : 1;
        if (upcoming.Count >= start + requested.Count &&
            requested.Select((item, i) => item.Id == upcoming[start + i].Id).All(matches => matches))
            return;

        SaveUndo();
        var ids = requested.Select(item => item.Id).ToHashSet();
        if (Shuffle)
        {
            // Keep raw library/playlist order unchanged for existing rows. Insert genuinely
            // new rows after the cursor so turning off shuffle retains the expected placement.
            var added = requested.Where(entry => !_indexById.ContainsKey(entry.Id));
            _items.InsertRange(Math.Max(0, _currentIndex + 1), added);
            _shuffleDeck.RemoveAll(ids.Contains);
            _shuffleDeck.InsertRange(0, requested.Skip(current is null ? 1 : 0).Select(item => item.Id));
        }
        else
        {
            _items.RemoveAll(entry => ids.Contains(entry.Id));
            var currentIndex = current is { } id ? _items.FindIndex(item => item.Id == id) : -1;
            _items.InsertRange(currentIndex + 1, requested);
        }

        RebuildIndexById();
        RestoreCurrent(current);
        // Mixed existing/new requests can both insert and move rows. Use the full
        // timeline reconciliation rather than the insert-only presentation fast path.
        OnChanged(QueueChangeKind.Move, normalizeShuffle: false, current, CurrentId(), requested.Select(item => item.Id).ToArray());
    }

    public void Move(int fromIndex, int toIndex)
    {
        if (fromIndex < 0 || fromIndex >= _items.Count || toIndex < 0 || toIndex >= _items.Count || fromIndex == toIndex) return;
        SaveUndo();
        var currentId = CurrentId();
        var item = _items[fromIndex];
        _items.RemoveAt(fromIndex);
        _items.Insert(toIndex, item);
        RebuildIndexById();
        RestoreCurrent(currentId);
        OnChanged(QueueChangeKind.Move, normalizeShuffle: false, currentId, CurrentId(), [item.Id]);
    }

    public void MoveMany(IReadOnlyCollection<Guid> ids, int toIndex)
    {
        if (ids.Count == 0 || _items.Count < 2) return;
        var selected = ids.ToHashSet();
        var moving = _items.Where(item => selected.Contains(item.Id)).ToList();
        if (moving.Count == 0) return;
        var targetId = toIndex >= 0 && toIndex < _items.Count ? _items[toIndex].Id : (Guid?)null;
        SaveUndo();
        var currentId = CurrentId();
        _items.RemoveAll(item => selected.Contains(item.Id));
        var insertion = targetId is { } target
            ? _items.FindIndex(item => item.Id == target)
            : _items.Count;
        if (insertion < 0) insertion = Math.Clamp(toIndex, 0, _items.Count);
        _items.InsertRange(insertion, moving);
        RebuildIndexById();
        RestoreCurrent(currentId);
        OnChanged(QueueChangeKind.Move, normalizeShuffle: false, currentId, CurrentId(), moving.Select(m => m.Id).ToArray());
    }

    public void MoveInPlaybackOrder(IReadOnlyCollection<Guid> ids, int toIndex)
    {
        if (ids.Count == 0 || _items.Count < 2) return;
        var selected = ids.ToHashSet();
        var currentId = CurrentId();
        if (currentId is { } current) selected.Remove(current);

        // The deck already contains unique upcoming occurrences. Walk it directly
        // instead of materializing and deduplicating the entire playback order.
        var prefixLength = _currentIndex + 1;
        var futureCount = Shuffle ? _shuffleDeck.Count : _items.Count - prefixLength;
        var requestedSlot = Math.Clamp(toIndex - 1, 0, futureCount);
        var moving = new List<QueueEntry>(selected.Count);
        var insertion = requestedSlot;
        for (var i = 0; i < futureCount; i++)
        {
            var id = Shuffle ? _shuffleDeck[i] : _items[prefixLength + i].Id;
            if (!selected.Contains(id)) continue;
            moving.Add(_items[_indexById[id]]);
            if (i < requestedSlot) insertion--;
        }
        if (moving.Count == 0) return;

        SaveUndo();
        if (Shuffle)
        {
            _shuffleDeck.RemoveAll(selected.Contains);
            _shuffleDeck.InsertRange(insertion, moving.Select(item => item.Id));
        }
        else
        {
            // A selection can also include played rows. Only remove upcoming occurrences.
            _items.RemoveAll(item => selected.Contains(item.Id) && _indexById[item.Id] >= prefixLength);
            _items.InsertRange(prefixLength + insertion, moving);
            RebuildIndexById();
            RestoreCurrent(currentId);
        }
        OnChanged(QueueChangeKind.Move, normalizeShuffle: false, currentId, CurrentId(), moving.Select(m => m.Id).ToArray());
    }

    public bool Remove(Guid id)
    {
        if (!_indexById.TryGetValue(id, out var index)) return false;
        SaveUndo();
        var currentId = CurrentId();
        var replacement = currentId == id ? ReplacementAfterRemoval(candidate => candidate == id) : currentId;
        _items.RemoveAt(index);
        RebuildIndexById();
        _shuffleDeck.Remove(id);
        _playHistory.RemoveAll(item => item == id);
        RestoreCurrent(replacement);
        OnChanged(QueueChangeKind.Remove, normalizeShuffle: currentId == id, currentId, CurrentId(), [id]);
        return true;
    }

    public int RemoveMany(IReadOnlyCollection<Guid> ids)
    {
        if (ids.Count == 0) return 0;
        var selected = ids.ToHashSet();
        var removed = _items.Count(item => selected.Contains(item.Id));
        if (removed == 0) return 0;
        SaveUndo();
        var currentId = CurrentId();
        var removedCurrent = currentId is { } cid && selected.Contains(cid);
        var replacement = removedCurrent ? ReplacementAfterRemoval(selected.Contains) : currentId;
        _items.RemoveAll(item => selected.Contains(item.Id));
        RebuildIndexById();
        _shuffleDeck.RemoveAll(item => selected.Contains(item));
        _playHistory.RemoveAll(item => selected.Contains(item));
        RestoreCurrent(replacement);
        OnChanged(
            _items.Count == 0 ? QueueChangeKind.Clear : QueueChangeKind.Remove,
            normalizeShuffle: removedCurrent,
            currentId,
            CurrentId(),
            selected.ToArray());
        return removed;
    }

    private Guid? ReplacementAfterRemoval(Predicate<Guid> removed)
    {
        if (Shuffle)
        {
            foreach (var id in _shuffleDeck)
                if (!removed(id)) return id;
            for (var i = _playHistory.Count - 1; i >= 0; --i)
                if (!removed(_playHistory[i])) return _playHistory[i];
        }
        for (var i = _currentIndex + 1; i < _items.Count; i++)
            if (!removed(_items[i].Id)) return _items[i].Id;
        for (var i = _currentIndex - 1; i >= 0; --i)
            if (!removed(_items[i].Id)) return _items[i].Id;
        return null;
    }

    public void MoveToTop(IReadOnlyCollection<Guid> ids) => MoveMany(ids, 0);

    public void MoveToBottom(IReadOnlyCollection<Guid> ids) => MoveMany(ids, _items.Count);

    public void ReplaceTrack(string path, Track replacement) =>
        UpdateMatchingTracks(track => track.Path.Equals(path, StringComparison.OrdinalIgnoreCase) ? replacement : null);

    public void UpdateMatchingTracks(Func<Track, Track?> update, bool includeHistory = true)
    {
        // Snapshots own queue structure, not independent copies of persistent file metadata.
        // Reuse replacement records across snapshots, including rows temporarily removed.
        Dictionary<QueueEntry, QueueEntry>? changed = includeHistory ? new(ReferenceEqualityComparer.Instance) : null;
        QueueEntry? Updated(QueueEntry entry)
        {
            if (changed is not null && changed.TryGetValue(entry, out var saved)) return saved;
            if (update(entry.Track) is not { } track) return null;
            var updated = ReferenceEquals(entry.Track, track) ? entry : entry with { Track = track };
            changed?.Add(entry, updated);
            return updated;
        }

        List<Guid>? updatedIds = null;
        var pathsChanged = false;
        for (var index = 0; index < _items.Count; index++)
        {
            if (Updated(_items[index]) is not { } replacement) continue;
            pathsChanged |= _items[index].Track.Path != replacement.Track.Path;
            _items[index] = replacement;
            updatedIds ??= [];
            updatedIds.Add(_items[index].Id);
        }
        if (includeHistory)
        {
            // Neighbouring snapshots share unchanged pages. Persistent metadata
            // should be updated exactly once in each page, including removed rows.
            var visited = new HashSet<QueueEntry[]>();
            foreach (var state in _undo.Concat(_redo))
            foreach (var page in state.Items)
            {
                if (!visited.Add(page)) continue;
                for (var i = 0; i < page.Length; i++)
                    if (Updated(page[i]) is { } saved) page[i] = saved;
            }
        }
        if (updatedIds is not null)
        {
            if (pathsChanged) SessionOrderId = Guid.NewGuid();
            var currentId = CurrentId();
            OnChanged(QueueChangeKind.TrackUpdated, normalizeShuffle: false, currentId, currentId, updatedIds);
        }
    }

    public Track? Advance(bool manual = false)
    {
        var next = PeekSuccessor(manual);
        if (next is null) return null;
        if (next.Id == CurrentEntryId) return Current;
        var previousIndex = _currentIndex;
        var previousId = CurrentId();
        if (Shuffle)
        {
            // At wrap, the staged occurrence is the *first* of the new cycle.
            // Exclude it, not the last entry of the previous cycle.
            if (_shuffleDeck.Count == 0)
            {
                SessionOrderId = Guid.NewGuid();
                RebuildShuffleDeck(excludedId: next.Id);
            }
            else _shuffleDeck.RemoveAt(0);
        }
        _currentIndex = _indexById[next.Id];
        var currentId = CurrentId();
        if (previousId is { } previous && currentId != previous) _playHistory.Add(previous);
        NormalizePlayingFlag(previousIndex);
        OnChanged(QueueChangeKind.Advance, normalizeShuffle: false, previousId, currentId);
        return Current;
    }

    public Track? Previous()
    {
        if (_items.Count == 0) return null;
        var previousIndex = _currentIndex;
        var previousId = CurrentId();
        if (_playHistory.Count > 0)
        {
            var targetId = _playHistory[^1];
            _playHistory.RemoveAt(_playHistory.Count - 1);
            if (_indexById.TryGetValue(targetId, out var targetIndex))
            {
                if (Shuffle && previousId is { } current && !_shuffleDeck.Contains(current)) _shuffleDeck.Insert(0, current);
                _currentIndex = targetIndex;
                _shuffleDeck.Remove(targetId);
            }
        }
        else if (_currentIndex > 0)
        {
            _currentIndex--;
            if (Shuffle)
            {
                if (previousId is { } prev && prev != CurrentId() && !_shuffleDeck.Contains(prev))
                    _shuffleDeck.Insert(0, prev);
                if (CurrentId() is { } cur) _shuffleDeck.Remove(cur);
            }
        }
        else if (RepeatMode == RepeatMode.All)
        {
            _currentIndex = _items.Count - 1;
            if (Shuffle)
            {
                if (previousId is { } prev && prev != CurrentId() && !_shuffleDeck.Contains(prev))
                    _shuffleDeck.Insert(0, prev);
                if (CurrentId() is { } cur) _shuffleDeck.Remove(cur);
            }
        }
        else return Current;
        NormalizePlayingFlag(previousIndex);
        OnChanged(QueueChangeKind.Previous, normalizeShuffle: false, previousId, CurrentId());
        return Current;
    }

    public void RestoreShuffleUpcoming(IEnumerable<string> paths)
    {
        _shuffleDeck.Clear();
        if (!Shuffle) return;
        var currentId = CurrentId();
        var byPath = new Dictionary<string, Queue<Guid>>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in _items)
        {
            if (item.Id == currentId) continue;
            if (!byPath.TryGetValue(item.Track.Path, out var matches))
                byPath.Add(item.Track.Path, matches = new Queue<Guid>());
            matches.Enqueue(item.Id);
        }
        foreach (var path in paths)
        {
            if (!byPath.TryGetValue(path, out var matches) || !matches.TryDequeue(out var id))
                continue;
            _shuffleDeck.Add(id);
        }
        // Absence means "already consumed", not "append to the next cycle".
        OnChanged(QueueChangeKind.Restore, normalizeShuffle: false, currentId, currentId);
    }

    public void RestoreShuffleUpcomingIndices(IEnumerable<int> indices)
    {
        if (!Shuffle) return;
        _shuffleDeck.Clear();
        var used = new HashSet<int>();
        foreach (var index in indices)
            if ((uint)index < (uint)_items.Count && index != _currentIndex && used.Add(index))
                _shuffleDeck.Add(_items[index].Id);
        OnChanged(QueueChangeKind.Restore, normalizeShuffle: false, CurrentEntryId, CurrentEntryId);
    }

    public bool Undo()
    {
        if (_undo.Count == 0) return false;
        var previousId = CurrentId();
        _redo.Push(Capture(_undo.Peek()));
        Restore(_undo.Pop());
        OnChanged(QueueChangeKind.UndoRedo, normalizeShuffle: true, previousId, CurrentId());
        return true;
    }

    public bool Redo()
    {
        if (_redo.Count == 0) return false;
        var previousId = CurrentId();
        _undo.Push(Capture(_redo.Peek()));
        Restore(_redo.Pop());
        OnChanged(QueueChangeKind.UndoRedo, normalizeShuffle: true, previousId, CurrentId());
        return true;
    }

    private static QueueEntry CreateEntry(Track track) => new(Guid.NewGuid(), track, DateTimeOffset.UtcNow);
    private Guid? CurrentId() => _currentIndex >= 0 && _currentIndex < _items.Count ? _items[_currentIndex].Id : null;

    private bool TryGetEntry(Guid id, out QueueEntry entry)
    {
        if (_indexById.TryGetValue(id, out var index) && (uint)index < (uint)_items.Count)
        {
            entry = _items[index];
            return true;
        }
        entry = null!;
        return false;
    }

    private void RebuildIndexById()
    {
        _indexById.Clear();
        _indexById.EnsureCapacity(_items.Count);
        for (var i = 0; i < _items.Count; i++)
            _indexById[_items[i].Id] = i;
    }

    private void SaveUndo()
    {
        _undo.Push(Capture(_undo.TryPeek(out var previous) ? previous : null));
        if (_undo.Count > 50)
        {
            var recent = _undo.Take(50).Reverse().ToArray();
            _undo.Clear();
            foreach (var state in recent) _undo.Push(state);
        }
        _redo.Clear();
    }

    private QueueState Capture(QueueState? previous) => new(
        CapturePages<QueueEntry>(_items, previous?.Items, ReferenceEqualityComparer.Instance),
        CurrentId(), Shuffle,
        CapturePages(_shuffleDeck, previous?.ShuffleDeck, EqualityComparer<Guid>.Default),
        CapturePages(_playHistory, previous?.PlayHistory, EqualityComparer<Guid>.Default));

    // Match pages by their first occurrence, so a single insertion or move can
    // shift the entire tail without copying it. Each snapshot stands alone and
    // dropping the oldest state also releases any pages used only by that state.
    private static T[][] CapturePages<T>(List<T> values, T[][]? previous, IEqualityComparer<T> comparer)
        where T : notnull
    {
        const int pageSize = 256;
        if (values.Count == 0) return [];
        ReadOnlySpan<T> source = CollectionsMarshal.AsSpan(values);
        if (previous is not null)
        {
            // Moving shuffled rows typically leaves both the raw order and history untouched.
            var matched = 0;
            foreach (var page in previous)
            {
                if (page.Length > source.Length - matched ||
                    !source.Slice(matched, page.Length).SequenceEqual(page, comparer))
                {
                    matched = -1;
                    break;
                }
                matched += page.Length;
            }
            if (matched == source.Length) return previous;
        }

        var pages = new List<T[]>((source.Length + pageSize - 1) / pageSize);
        var byFirst = new Dictionary<T, T[]>(previous?.Length ?? 0, comparer);
        if (previous is not null)
            foreach (var page in previous)
                if (page.Length >= pageSize / 2) byFirst.TryAdd(page[0], page);

        var start = 0;
        for (var i = 0; i < source.Length;)
        {
            if (byFirst.TryGetValue(source[i], out var page) && page.Length <= source.Length - i
                && source.Slice(i, page.Length).SequenceEqual(page, comparer))
            {
                if (i > start) pages.Add(source[start..i].ToArray());
                pages.Add(page);
                i += page.Length;
                start = i;
            }
            else
            {
                i++;
                if (i - start < pageSize) continue;
                pages.Add(source[start..i].ToArray());
                start = i;
            }
        }
        if (start < source.Length) pages.Add(source[start..].ToArray());
        return pages.ToArray();
    }

    private void Restore(QueueState state)
    {
        var liveId = CurrentId();
        var keepLiveCursor = liveId.HasValue && state.Items.Any(page => page.Any(item => item.Id == liveId));
        // Undo edits, not intervening playback or the user's shuffle toggle.
        var keepNavigation = keepLiveCursor && (liveId != state.CurrentId || Shuffle != state.Shuffle);
        var liveEntries = keepNavigation && Shuffle ? _indexById.Keys.ToHashSet() : null;
        var liveDeck = keepNavigation && Shuffle ? _shuffleDeck.ToArray() : [];

        _items.Clear();
        foreach (var page in state.Items) _items.AddRange(page);
        RebuildIndexById();
        RestoreCurrent(keepLiveCursor ? liveId : state.CurrentId);
        if (!keepNavigation)
        {
            _playHistory.Clear();
            foreach (var page in state.PlayHistory) _playHistory.AddRange(page);
        }
        _playHistory.RemoveAll(id => !_indexById.ContainsKey(id));

        _shuffleDeck.Clear();
        if (!Shuffle) return;
        if (!state.Shuffle && !keepNavigation)
        {
            RebuildShuffleDeck();
            return;
        }
        if (!keepNavigation)
        {
            foreach (var page in state.ShuffleDeck) _shuffleDeck.AddRange(page);
            return;
        }

        var remaining = liveDeck.ToHashSet();
        var seen = new HashSet<Guid>();
        if (CurrentId() is { } current) seen.Add(current);
        void AddIfUpcoming(Guid id)
        {
            if (_indexById.ContainsKey(id) && (!liveEntries!.Contains(id) || remaining.Contains(id)) && seen.Add(id))
                _shuffleDeck.Add(id);
        }

        // Revert ordering for the edited deck, without resurrecting songs already heard.
        if (state.Shuffle)
            foreach (var page in state.ShuffleDeck)
                foreach (var id in page) AddIfUpcoming(id);
        foreach (var id in liveDeck) AddIfUpcoming(id);
        if (!state.Shuffle)
            foreach (var item in _items) AddIfUpcoming(item.Id);
    }

    private void RestoreCurrent(Guid? id)
    {
        _currentIndex = id is { } targetId && _indexById.TryGetValue(targetId, out var index)
            ? index
            : (_items.Count == 0 ? -1 : 0);
        if (_currentIndex < 0 && _items.Count > 0) _currentIndex = Math.Min(_items.Count - 1, Math.Max(0, _currentIndex));
        NormalizePlayingFlag();
    }

    private void NormalizePlayingFlag(int? previousIndexHint = null)
    {
        if (previousIndexHint is { } prev)
        {
            if ((uint)prev < (uint)_items.Count && prev != _currentIndex && _items[prev].IsPlaying)
                _items[prev] = _items[prev] with { IsPlaying = false };
            if ((uint)_currentIndex < (uint)_items.Count && !_items[_currentIndex].IsPlaying)
                _items[_currentIndex] = _items[_currentIndex] with { IsPlaying = true };
            return;
        }

        for (var i = 0; i < _items.Count; i++)
        {
            var playing = i == _currentIndex;
            if (_items[i].IsPlaying != playing)
                _items[i] = _items[i] with { IsPlaying = playing };
        }
    }

    private void RebuildShuffleDeck(Guid? excludedId = null)
    {
        _shuffleDeck.Clear();
        excludedId ??= CurrentId();
        foreach (var item in _items)
            if (item.Id != excludedId) _shuffleDeck.Add(item.Id);
        for (var index = _shuffleDeck.Count - 1; index > 0; index--)
        {
            var swap = _random.Next(index + 1);
            (_shuffleDeck[index], _shuffleDeck[swap]) = (_shuffleDeck[swap], _shuffleDeck[index]);
        }
    }

    private void NormalizeShuffleDeck()
    {
        if (!Shuffle)
        {
            _shuffleDeck.Clear();
            return;
        }

        var currentId = CurrentId();
        var seen = new HashSet<Guid>(_shuffleDeck.Count);
        _shuffleDeck.RemoveAll(id =>
            id == currentId
            || !_indexById.ContainsKey(id)
            || !seen.Add(id));
    }

    private void OnChanged(
        QueueChangeKind kind,
        bool normalizeShuffle,
        Guid? previousCurrentId,
        Guid? currentId,
        IReadOnlyCollection<Guid>? affectedIds = null)
    {
        if (previousCurrentId != currentId || kind is QueueChangeKind.ShuffleChanged or QueueChangeKind.Restore ||
            _shuffleDeck.Count != 0)
            _shuffleWrapFirst = null;
        if (kind is not (QueueChangeKind.Advance or QueueChangeKind.RepeatChanged or QueueChangeKind.TrackUpdated)
            && (Shuffle || kind is not (QueueChangeKind.Select or QueueChangeKind.Previous)))
            SessionOrderId = Guid.NewGuid();
        if (normalizeShuffle) NormalizeShuffleDeck();
        // Removing the current row can promote the last history row back to current.
        // Do not advertise a Previous that can only navigate to itself.
        while (_playHistory.Count > 0 && _playHistory[^1] == currentId)
            _playHistory.RemoveAt(_playHistory.Count - 1);
        QueueChanged?.Invoke(this, new QueueChangedEventArgs(kind, previousCurrentId, currentId, affectedIds));
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private sealed record QueueState(QueueEntry[][] Items, Guid? CurrentId, bool Shuffle, Guid[][] ShuffleDeck, Guid[][] PlayHistory);
}
