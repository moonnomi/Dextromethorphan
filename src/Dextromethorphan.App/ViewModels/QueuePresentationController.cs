using System.Collections.Concurrent;
using Dextromethorphan.App.UI;
using Dextromethorphan.Core.Abstractions;
using Dextromethorphan.Core.Models;

namespace Dextromethorphan.App.ViewModels;

internal sealed class QueuePresentationController : IQueueRowContext, IDisposable
{
    private const int LookAheadCount = 24;
    private const int LookBehindCount = 8;
    private const int IncrementalMoveThreshold = 16;
    private const int IncrementalEditThreshold = 16;
    private const int MaxArtworkConcurrency = 4;

    private readonly IPlaybackQueue _queue;
    private readonly ArtworkResolutionState _resolvedArtwork;
    private readonly Func<string, string?> _getPlaybackFailure;
    private readonly Func<Track, CancellationToken, Task<string?>> _resolveArtworkAsync;
    private readonly ArtworkPropertyUpdateBatcher _artworkUpdates;
    private readonly IApplicationLog _applicationLog;
    private readonly CancellationToken _lifetimeToken;

    private readonly Dictionary<Guid, QueueEntryViewModel> _rowsById = [];
    private readonly Dictionary<Guid, int> _shuffleSlotById = [];
    private readonly SemaphoreSlim _artworkConcurrency = new(MaxArtworkConcurrency, MaxArtworkConcurrency);
    private readonly object _artworkGate = new();
    private readonly Dictionary<string, CancellationTokenSource> _inFlightArtworkByKey = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _demandedArtworkKeys = new(StringComparer.OrdinalIgnoreCase);

    private int _linearCurrentIndex = -1;
    private int _shuffleHeadSlot;
    private Guid? _currentEntryId;
    private Guid? _nextEntryId;
    private bool _panelExpanded;
    private int _visibleStart = -1;
    private int _visibleEnd = -1;
    private long _artworkGeneration;
    private bool _isShuttingDown;
    private TimeSpan _remainingKnownDuration;
    private int _unknownUpcomingDurationCount;
    private int _lastReportedUpcomingCount = -1;
    private TimeSpan _lastReportedRemainingDuration = TimeSpan.MinValue;
    private int _lastReportedUnknownCount = -1;
    private int _lastReportedTotalCount = -1;
    private RepeatMode _lastReportedRepeatMode = (RepeatMode)(-1);
    private bool _lastReportedShuffle;
    private bool _isCurrentEntryOffscreen;

    public QueuePresentationController(
        IPlaybackQueue queue,
        ArtworkResolutionState resolvedArtwork,
        Func<string, string?> getPlaybackFailure,
        Func<Track, CancellationToken, Task<string?>> resolveArtworkAsync,
        ArtworkPropertyUpdateBatcher artworkUpdates,
        IApplicationLog applicationLog,
        CancellationToken lifetimeToken)
    {
        _queue = queue;
        _resolvedArtwork = resolvedArtwork;
        _getPlaybackFailure = getPlaybackFailure;
        _resolveArtworkAsync = resolveArtworkAsync;
        _artworkUpdates = artworkUpdates;
        _applicationLog = applicationLog;
        _lifetimeToken = lifetimeToken;
    }

    public ObservableRangeCollection<QueueEntryViewModel> Queue { get; } = new();
    public Guid? CurrentEntryId => _currentEntryId;
    public int PlaybackCount => _queue.PlaybackCount;
    public int RemainingUpcomingCount => _queue.UpcomingCount;
    public TimeSpan RemainingKnownDuration => _remainingKnownDuration;
    public int UnknownUpcomingDurationCount => _unknownUpcomingDurationCount;
    public bool IsCurrentEntryOffscreen => _isCurrentEntryOffscreen;

    public event EventHandler<Guid?>? CurrentEntryChanged;
    public event EventHandler? SummaryChanged;
    public event EventHandler? OffscreenStateChanged;

    public QueueEntryViewModel? FindCurrentRow() =>
        _currentEntryId is { } id && _rowsById.TryGetValue(id, out var row) ? row : null;

    public int GetIndex(QueueEntryViewModel row) => row.RawIndex;

    public int GetPlaybackIndex(QueueEntryViewModel row)
    {
        if (_queue.Shuffle)
        {
            if (row.Entry.Id == _currentEntryId) return 0;
            if (_shuffleSlotById.TryGetValue(row.Entry.Id, out var slot))
            {
                var relative = slot - _shuffleHeadSlot + 1;
                return relative >= 1 ? relative : -1;
            }
            return -1;
        }

        if (_linearCurrentIndex < 0) return row.RawIndex;
        return row.RawIndex < _linearCurrentIndex ? -1 : row.RawIndex - _linearCurrentIndex;
    }

    public void SetPanelExpanded(bool expanded)
    {
        if (_panelExpanded == expanded) return;
        _panelExpanded = expanded;
        UpdateIsCurrentEntryOffscreen();
        RefreshArtworkDemand();
    }

    public void SetVisibleRange(int firstVisibleIndex, int lastVisibleIndex)
    {
        if (firstVisibleIndex < 0 || lastVisibleIndex < firstVisibleIndex)
        {
            if (_visibleStart == -1 && _visibleEnd == -1) return;
            _visibleStart = -1;
            _visibleEnd = -1;
        }
        else
        {
            if (_visibleStart == firstVisibleIndex && _visibleEnd == lastVisibleIndex) return;
            _visibleStart = firstVisibleIndex;
            _visibleEnd = lastVisibleIndex;
        }

        UpdateIsCurrentEntryOffscreen();
        if (_panelExpanded)
            RefreshArtworkDemand();
    }

    public void InvalidateArtwork(bool reResolve = true)
    {
        CancelAllArtwork();
        if (reResolve) RefreshArtworkDemand();
    }

    public void Shutdown()
    {
        _isShuttingDown = true;
        CancelAllArtwork();
    }

    public void Reconcile(QueueChangedEventArgs? args)
    {
        var previousCurrentId = _currentEntryId;
        var metricsUpdated = false;
        var fastPathApplied = args is not null && TryApplyFastPath(args, out metricsUpdated);
        if (!fastPathApplied)
            ReconcileFullOrIncremental(args);

        if (!metricsUpdated)
            RecalculateUpcomingMetrics();

        if (_currentEntryId != previousCurrentId)
            CurrentEntryChanged?.Invoke(this, _currentEntryId);

        NotifySummaryIfChanged();
        UpdateIsCurrentEntryOffscreen();
        RefreshArtworkDemand();
    }

    public void UpdateFailureForPath(string trackPath)
    {
        if (string.IsNullOrWhiteSpace(trackPath) || Queue.Count == 0) return;
        var failure = _getPlaybackFailure(trackPath);
        foreach (var row in Queue)
        {
            if (!row.Track.Path.Equals(trackPath, StringComparison.OrdinalIgnoreCase)) continue;
            var playbackIndex = GetPlaybackIndex(row);
            row.Update(
                row.Entry,
                row.RawIndex,
                playbackIndex,
                playbackIndex < 0,
                row.IsNext,
                failure,
                this);
        }
    }

    private bool TryApplyFastPath(QueueChangedEventArgs args, out bool metricsUpdated)
    {
        metricsUpdated = false;
        switch (args.Kind)
        {
            case QueueChangeKind.RepeatChanged:
                metricsUpdated = true;
                return true;

            case QueueChangeKind.TrackUpdated:
            {
                if (args.AffectedIds.Count == 0)
                {
                    metricsUpdated = true;
                    return true;
                }
                foreach (var id in args.AffectedIds)
                {
                    if (!_rowsById.TryGetValue(id, out var row)) continue;
                    var updatedEntry = _queue.GetEntry(id);
                    if (updatedEntry is null) return false;
                    var playbackIndex = GetPlaybackIndex(row);
                    row.Update(
                        updatedEntry,
                        row.RawIndex,
                        playbackIndex,
                        playbackIndex < 0,
                        row.IsNext,
                        _getPlaybackFailure(updatedEntry.Track.Path),
                        this);
                }
                return true;
            }

            case QueueChangeKind.Advance:
            case QueueChangeKind.Previous:
            case QueueChangeKind.Select:
                return TryApplyPlaybackTransitionFastPath(args, out metricsUpdated);

            case QueueChangeKind.Insert:
                return TryApplyInsertFastPath(args, out metricsUpdated);

            case QueueChangeKind.Remove:
                return TryApplyRemoveFastPath(args);

            default:
                return false;
        }
    }

    private bool TryApplyPlaybackTransitionFastPath(QueueChangedEventArgs args, out bool metricsUpdated)
    {
        metricsUpdated = false;
        if (Queue.Count != _queue.Items.Count) return false;

        if (!_queue.Shuffle)
        {
            var oldLinearIndex = _linearCurrentIndex;
            var newLinearIndex = _queue.CurrentIndex;
            var oldNextId = _nextEntryId;
            var newNextEntry = _queue.PeekNextEntry();
            _linearCurrentIndex = newLinearIndex;
            _currentEntryId = _queue.CurrentEntryId;
            _nextEntryId = newNextEntry?.Id;

            if (oldLinearIndex < 0 || newLinearIndex < 0)
            {
                for (var i = 0; i < Queue.Count; i++)
                    UpdateLinearRowAt(i);
                return true;
            }

            var start = Math.Max(0, Math.Min(oldLinearIndex, newLinearIndex));
            var end = Math.Min(Queue.Count - 1, Math.Max(oldLinearIndex, newLinearIndex) + 1);
            for (var i = start; i <= end; i++)
                UpdateLinearRowAt(i);

            if (oldNextId is { } prevNext && _rowsById.TryGetValue(prevNext, out var prevNextRow))
            {
                var idx = prevNextRow.RawIndex;
                if (idx < start || idx > end)
                    UpdateLinearRowAt(idx);
            }

            if (newLinearIndex == oldLinearIndex + 1)
            {
                AdjustRemainingForDuration(_queue.Items[newLinearIndex].Track, -1);
                metricsUpdated = true;
            }
            else if (newLinearIndex == oldLinearIndex - 1)
            {
                AdjustRemainingForDuration(_queue.Items[oldLinearIndex].Track, +1);
                metricsUpdated = true;
            }
            else if (newLinearIndex == oldLinearIndex)
            {
                metricsUpdated = true;
            }

            return true;
        }

        // In Shuffle mode, sequential Advance normally keeps TimelineOrder unchanged:
        // oldCurrent stays right before newCurrent (= old head of shuffle deck).
        if (args.Kind != QueueChangeKind.Advance) return false;

        var previousCurrentId = _currentEntryId;
        var nextCurrentId = _queue.CurrentEntryId;
        if (previousCurrentId == nextCurrentId)
        {
            if (nextCurrentId is { } sameId && _rowsById.TryGetValue(sameId, out var sameRow))
            {
                var entry = _queue.GetEntry(sameId);
                if (entry is not null)
                    sameRow.Update(entry, sameRow.RawIndex, 0, false, false, _getPlaybackFailure(entry.Track.Path), this);
            }
            metricsUpdated = true;
            return true;
        }

        if (previousCurrentId is not { } prevId
            || nextCurrentId is not { } nextId
            || !_rowsById.TryGetValue(prevId, out var prevRow)
            || !_rowsById.TryGetValue(nextId, out var nextRow)
            || prevRow.RawIndex + 1 != nextRow.RawIndex
            || !_shuffleSlotById.TryGetValue(nextId, out var nextSlot)
            || nextSlot != _shuffleHeadSlot)
        {
            return false;
        }

        _shuffleSlotById.Remove(nextId);
        _shuffleHeadSlot++;
        _currentEntryId = nextId;
        var previousNextId = _nextEntryId;
        var upcoming = _queue.PeekNextEntry();
        _nextEntryId = upcoming?.Id;

        var prevEntry = _queue.GetEntry(prevId);
        var nextEntry = _queue.GetEntry(nextId);
        if (prevEntry is null || nextEntry is null) return false;

        prevRow.Update(prevEntry, prevRow.RawIndex, -1, isPast: true, isNext: false, _getPlaybackFailure(prevEntry.Track.Path), this);
        nextRow.Update(nextEntry, nextRow.RawIndex, 0, isPast: false, isNext: false, _getPlaybackFailure(nextEntry.Track.Path), this);

        if (previousNextId is { } oldNextGuid
            && oldNextGuid != nextId
            && oldNextGuid != _nextEntryId
            && _rowsById.TryGetValue(oldNextGuid, out var oldNextRow))
        {
            var oldNextPlayback = GetPlaybackIndex(oldNextRow);
            oldNextRow.Update(oldNextRow.Entry, oldNextRow.RawIndex, oldNextPlayback, oldNextPlayback < 0, isNext: false, _getPlaybackFailure(oldNextRow.Track.Path), this);
        }

        if (_nextEntryId is { } newNextGuid && _rowsById.TryGetValue(newNextGuid, out var newNextRow))
        {
            newNextRow.Update(newNextRow.Entry, newNextRow.RawIndex, 1, isPast: false, isNext: true, _getPlaybackFailure(newNextRow.Track.Path), this);
        }

        AdjustRemainingForDuration(nextEntry.Track, -1);
        metricsUpdated = true;
        return true;
    }

    private bool TryApplyInsertFastPath(QueueChangedEventArgs args, out bool metricsUpdated)
    {
        metricsUpdated = false;
        if (args.AffectedIds.Count == 0
            || args.AffectedIds.Count > IncrementalEditThreshold
            || Queue.Count == 0
            || Queue.Count + args.AffectedIds.Count != _queue.Items.Count)
        {
            return false;
        }

        if (!_queue.Shuffle)
        {
            // Check if all additions were appended at the end (Queue.Add).
            var firstInsertedIndex = _queue.Items.Count - args.AffectedIds.Count;
            var allAppended = true;
            var offset = 0;
            foreach (var id in args.AffectedIds)
            {
                if (_queue.Items[firstInsertedIndex + offset].Id != id)
                {
                    allAppended = false;
                    break;
                }
                offset++;
            }

            if (allAppended)
            {
                var oldNextId = _nextEntryId;
                _linearCurrentIndex = _queue.CurrentIndex;
                _currentEntryId = _queue.CurrentEntryId;
                _nextEntryId = _queue.PeekNextEntry()?.Id;

                for (var i = firstInsertedIndex; i < _queue.Items.Count; i++)
                {
                    var entry = _queue.Items[i];
                    var playbackIdx = _linearCurrentIndex < 0 ? i : i - _linearCurrentIndex;
                    var row = CreateRow(entry, i, playbackIdx, playbackIdx < 0, playbackIdx == 1);
                    _rowsById[entry.Id] = row;
                    Queue.Add(row);
                    AdjustRemainingForDuration(entry.Track, +1);
                }

                if (oldNextId != _nextEntryId && _nextEntryId is { } nid && nid != _queue.Items[firstInsertedIndex].Id && _rowsById.TryGetValue(nid, out var nextRow))
                    UpdateLinearRowAt(nextRow.RawIndex);

                metricsUpdated = true;
                return true;
            }

            // Small insertion inside the timeline (e.g. PlayNext / InsertAtPlaybackIndex).
            var insertAt = _queue.IndexOf(args.AffectedIds.First());
            if (insertAt < 0) return false;
            var count = args.AffectedIds.Count;
            var idx = 0;
            foreach (var id in args.AffectedIds)
            {
                if (_queue.IndexOf(id) != insertAt + idx) return false;
                idx++;
            }

            var prevNext = _nextEntryId;
            _linearCurrentIndex = _queue.CurrentIndex;
            _currentEntryId = _queue.CurrentEntryId;
            _nextEntryId = _queue.PeekNextEntry()?.Id;

            for (var i = 0; i < count; i++)
            {
                var pos = insertAt + i;
                var entry = _queue.Items[pos];
                var playbackIdx = _linearCurrentIndex < 0 ? pos : pos - _linearCurrentIndex;
                var row = CreateRow(entry, pos, playbackIdx, playbackIdx < 0, playbackIdx == 1);
                _rowsById[entry.Id] = row;
                Queue.Insert(pos, row);
            }

            for (var i = insertAt + count; i < Queue.Count; i++)
                Queue[i].RawIndex = i;

            if (prevNext is { } oldNid && oldNid != _nextEntryId && _rowsById.TryGetValue(oldNid, out var oldNextRow))
                UpdateLinearRowAt(oldNextRow.RawIndex);
            if (_nextEntryId is { } newNid && _rowsById.TryGetValue(newNid, out var newNextRow))
                UpdateLinearRowAt(newNextRow.RawIndex);

            return true;
        }

        // In Shuffle mode, if additions are appended at the end of TimelineOrder (typical Add), insert them directly.
        if (args.PreviousCurrentId != _queue.CurrentEntryId) return false;
        var prevShuffleNext = _nextEntryId;
        var timelineTailStart = Queue.Count;
        var maxSlot = _shuffleHeadSlot + _shuffleSlotById.Count;
        // Verify none of the existing rows are displaced by rebuilding only if PlayNext/InsertAtPlaybackIndex put items in the middle.
        // For Queue.Add, _shuffleDeck had items appended at the end.
        var timeline = _queue.TimelineOrder;
        if (timeline.Count != _queue.Items.Count) return false;
        for (var i = 0; i < timelineTailStart; i++)
        {
            if (timeline[i].Id != Queue[i].Entry.Id)
                return false;
        }

        RebuildShuffleLookup(_queue.PlaybackOrder);
        _currentEntryId = _queue.CurrentEntryId;
        _nextEntryId = _queue.PeekNextEntry()?.Id;
        for (var i = timelineTailStart; i < timeline.Count; i++)
        {
            var entry = timeline[i];
            var playbackIdx = _shuffleSlotById.TryGetValue(entry.Id, out var slot)
                ? slot - _shuffleHeadSlot + 1
                : -1;
            var row = CreateRow(entry, i, playbackIdx, playbackIdx < 0, playbackIdx == 1);
            _rowsById[entry.Id] = row;
            Queue.Add(row);
        }

        if (prevShuffleNext is { } oldShuffleNext && oldShuffleNext != _nextEntryId && _rowsById.TryGetValue(oldShuffleNext, out var oldNext))
        {
            var pb = GetPlaybackIndex(oldNext);
            oldNext.Update(oldNext.Entry, oldNext.RawIndex, pb, pb < 0, false, _getPlaybackFailure(oldNext.Track.Path), this);
        }
        if (_nextEntryId is { } newShuffleNext && _rowsById.TryGetValue(newShuffleNext, out var newNext))
        {
            newNext.Update(newNext.Entry, newNext.RawIndex, 1, false, true, _getPlaybackFailure(newNext.Track.Path), this);
        }
        return true;
    }

    private bool TryApplyRemoveFastPath(QueueChangedEventArgs args)
    {
        if (args.AffectedIds.Count == 0
            || args.AffectedIds.Count > IncrementalEditThreshold
            || (_queue.Shuffle && args.PreviousCurrentId != _queue.CurrentEntryId))
        {
            return false;
        }

        var minRemovedIndex = int.MaxValue;
        foreach (var id in args.AffectedIds)
        {
            if (!_rowsById.TryGetValue(id, out var row)) return false;
            var removeIndex = row.RawIndex;
            if ((uint)removeIndex >= (uint)Queue.Count || Queue[removeIndex].Entry.Id != id)
            {
                removeIndex = Queue.IndexOf(row);
                if (removeIndex < 0) return false;
            }

            Queue.RemoveAt(removeIndex);
            _rowsById.Remove(id);
            _shuffleSlotById.Remove(id);
            if (removeIndex < minRemovedIndex) minRemovedIndex = removeIndex;
        }

        for (var i = minRemovedIndex; i < Queue.Count; i++)
            Queue[i].RawIndex = i;

        if (_queue.Shuffle)
        {
            RebuildShuffleLookup(_queue.PlaybackOrder);
        }
        else
        {
            _linearCurrentIndex = _queue.CurrentIndex;
        }

        var prevCurrent = _currentEntryId;
        var prevNext = _nextEntryId;
        _currentEntryId = _queue.CurrentEntryId;
        _nextEntryId = _queue.PeekNextEntry()?.Id;

        RefreshRowStates([prevCurrent, _currentEntryId, prevNext, _nextEntryId]);
        return true;
    }

    private void ReconcileFullOrIncremental(QueueChangedEventArgs? args)
    {
        if (_queue.Items.Count == 0)
        {
            CancelAllArtwork();
            _rowsById.Clear();
            _shuffleSlotById.Clear();
            _linearCurrentIndex = -1;
            _shuffleHeadSlot = 0;
            _currentEntryId = null;
            _nextEntryId = null;
            if (Queue.Count > 0) Queue.Clear();
            return;
        }

        if (args?.Kind is QueueChangeKind.Replace or QueueChangeKind.Clear)
            CancelAllArtwork();

        var playbackOrder = _queue.PlaybackOrder;
        var timeline = _queue.TimelineOrder;
        _currentEntryId = _queue.CurrentEntryId;
        _nextEntryId = _queue.PeekNextEntry()?.Id;

        if (_queue.Shuffle)
        {
            RebuildShuffleLookup(playbackOrder);
        }
        else
        {
            _shuffleSlotById.Clear();
            _shuffleHeadSlot = 0;
            _linearCurrentIndex = _queue.CurrentIndex;
        }

        var targetRows = new List<QueueEntryViewModel>(timeline.Count);
        var nextRowsById = new Dictionary<Guid, QueueEntryViewModel>(timeline.Count);

        for (var i = 0; i < timeline.Count; i++)
        {
            var entry = timeline[i];
            var playbackIndex = ComputePlaybackIndexFromState(entry.Id, i);
            var isPast = playbackIndex < 0;
            var isNext = playbackIndex == 1;
            var failure = _getPlaybackFailure(entry.Track.Path);

            if (_rowsById.TryGetValue(entry.Id, out var existing))
            {
                existing.Update(entry, i, playbackIndex, isPast, isNext, failure, this);
                targetRows.Add(existing);
                nextRowsById[entry.Id] = existing;
            }
            else
            {
                var created = CreateRow(entry, i, playbackIndex, isPast, isNext);
                targetRows.Add(created);
                nextRowsById[entry.Id] = created;
            }
        }

        _rowsById.Clear();
        foreach (var (id, row) in nextRowsById)
            _rowsById[id] = row;

        ApplyTargetRowsToCollection(targetRows, args);
    }

    private void ApplyTargetRowsToCollection(List<QueueEntryViewModel> targetRows, QueueChangedEventArgs? args)
    {
        if (Queue.Count == 0)
        {
            Queue.ReplaceRange(targetRows);
            return;
        }

        // Fast equality check: if order is identical, 0 collection notifications needed.
        if (Queue.Count == targetRows.Count)
        {
            var firstDiff = -1;
            for (var i = 0; i < targetRows.Count; i++)
            {
                if (!ReferenceEquals(Queue[i], targetRows[i]))
                {
                    firstDiff = i;
                    break;
                }
            }

            if (firstDiff < 0) return;

            var lastDiff = targetRows.Count - 1;
            while (lastDiff > firstDiff && ReferenceEquals(Queue[lastDiff], targetRows[lastDiff]))
                lastDiff--;

            // Single move backward/forward across any span (including 10k items).
            if (ReferenceEquals(Queue[lastDiff], targetRows[firstDiff]))
            {
                var shiftedMatch = true;
                for (var i = firstDiff; i < lastDiff; i++)
                {
                    if (!ReferenceEquals(Queue[i], targetRows[i + 1]))
                    {
                        shiftedMatch = false;
                        break;
                    }
                }
                if (shiftedMatch)
                {
                    Queue.Move(lastDiff, firstDiff);
                    return;
                }
            }

            if (ReferenceEquals(Queue[firstDiff], targetRows[lastDiff]))
            {
                var shiftedMatch = true;
                for (var i = firstDiff; i < lastDiff; i++)
                {
                    if (!ReferenceEquals(Queue[i + 1], targetRows[i]))
                    {
                        shiftedMatch = false;
                        break;
                    }
                }
                if (shiftedMatch)
                {
                    Queue.Move(firstDiff, lastDiff);
                    return;
                }
            }

            // Multi-item move for small selection (e.g. MoveInPlaybackOrder / MoveMany).
            if (args?.Kind == QueueChangeKind.Move && args.AffectedIds.Count is > 0 and <= IncrementalMoveThreshold)
            {
                var affected = args.AffectedIds.ToHashSet();
                for (var targetIdx = 0; targetIdx < targetRows.Count; targetIdx++)
                {
                    var row = targetRows[targetIdx];
                    if (!affected.Contains(row.Entry.Id)) continue;
                    var currentIdx = Queue.IndexOf(row);
                    if (currentIdx >= 0 && currentIdx != targetIdx)
                        Queue.Move(currentIdx, targetIdx);
                }

                // Verify exact alignment; fall back only if unexpected mismatch.
                var aligned = true;
                for (var i = firstDiff; i <= lastDiff; i++)
                {
                    if (!ReferenceEquals(Queue[i], targetRows[i]))
                    {
                        aligned = false;
                        break;
                    }
                }
                if (aligned) return;
            }
        }
        else if (Math.Abs(Queue.Count - targetRows.Count) <= IncrementalEditThreshold)
        {
            // Small undo of Add/Remove where the rest of the list kept the exact relative order.
            if (TryApplySmallInsertOrRemoveDiff(targetRows))
                return;
        }

        Queue.ReplaceRange(targetRows);
    }

    private bool TryApplySmallInsertOrRemoveDiff(List<QueueEntryViewModel> targetRows)
    {
        if (Queue.Count > targetRows.Count)
        {
            var targetIds = new HashSet<Guid>(targetRows.Count);
            foreach (var row in targetRows) targetIds.Add(row.Entry.Id);

            var removed = 0;
            for (var i = Queue.Count - 1; i >= 0; i--)
            {
                if (targetIds.Contains(Queue[i].Entry.Id)) continue;
                Queue.RemoveAt(i);
                removed++;
                if (removed > IncrementalEditThreshold) return false;
            }

            if (Queue.Count != targetRows.Count) return false;
            for (var i = 0; i < targetRows.Count; i++)
            {
                if (!ReferenceEquals(Queue[i], targetRows[i]))
                    return false;
            }
            return true;
        }
        else
        {
            var existingIds = new HashSet<Guid>(Queue.Count);
            foreach (var row in Queue) existingIds.Add(row.Entry.Id);

            var inserted = 0;
            for (var i = 0; i < targetRows.Count; i++)
            {
                if (existingIds.Contains(targetRows[i].Entry.Id)) continue;
                Queue.Insert(i, targetRows[i]);
                inserted++;
                if (inserted > IncrementalEditThreshold) return false;
            }

            if (Queue.Count != targetRows.Count) return false;
            for (var i = 0; i < targetRows.Count; i++)
            {
                if (!ReferenceEquals(Queue[i], targetRows[i]))
                    return false;
            }
            return true;
        }
    }

    private void RebuildShuffleLookup(IReadOnlyList<QueueEntry> playbackOrder)
    {
        _shuffleSlotById.Clear();
        _shuffleHeadSlot = 0;
        var slot = 0;
        for (var i = 0; i < playbackOrder.Count; i++)
        {
            var id = playbackOrder[i].Id;
            if (id == _currentEntryId) continue;
            _shuffleSlotById[id] = slot++;
        }
    }

    private int ComputePlaybackIndexFromState(Guid entryId, int timelineIndex)
    {
        if (_queue.Shuffle)
        {
            if (entryId == _currentEntryId) return 0;
            if (_shuffleSlotById.TryGetValue(entryId, out var slot))
                return slot - _shuffleHeadSlot + 1;
            return -1;
        }

        if (_linearCurrentIndex < 0) return timelineIndex;
        return timelineIndex < _linearCurrentIndex ? -1 : timelineIndex - _linearCurrentIndex;
    }

    private void UpdateLinearRowAt(int index)
    {
        if ((uint)index >= (uint)Queue.Count || (uint)index >= (uint)_queue.Items.Count) return;
        var entry = _queue.Items[index];
        var playbackIndex = _linearCurrentIndex < 0 ? index : (index < _linearCurrentIndex ? -1 : index - _linearCurrentIndex);
        Queue[index].Update(
            entry,
            index,
            playbackIndex,
            playbackIndex < 0,
            playbackIndex == 1,
            _getPlaybackFailure(entry.Track.Path),
            this);
    }

    private void RefreshRowStates(ReadOnlySpan<Guid?> candidateIds)
    {
        foreach (var candidate in candidateIds)
        {
            if (candidate is not { } id || !_rowsById.TryGetValue(id, out var row)) continue;
            var entry = _queue.GetEntry(id);
            if (entry is null) continue;
            var playbackIndex = GetPlaybackIndex(row);
            row.Update(
                entry,
                row.RawIndex,
                playbackIndex,
                playbackIndex < 0,
                playbackIndex == 1,
                _getPlaybackFailure(entry.Track.Path),
                this);
        }
    }

    private QueueEntryViewModel CreateRow(QueueEntry entry, int index, int playbackIndex, bool isPast, bool isNext)
    {
        string? artwork = null;
        if (_resolvedArtwork.TryGetKnownPath(entry.Track.Path, out var known))
            artwork = known;
        var row = new QueueEntryViewModel(
            entry,
            artwork,
            index,
            playbackIndex,
            isPast,
            isNext,
            _getPlaybackFailure(entry.Track.Path));
        row.AttachContext(this);
        return row;
    }

    private void RefreshArtworkDemand()
    {
        if (_isShuttingDown || Queue.Count == 0)
        {
            CancelAllArtwork();
            return;
        }

        var demands = CollectArtworkDemands();
        if (demands.Count == 0)
        {
            CancelUndemandedArtwork(EmptyStringSet);
            return;
        }

        var demandedKeys = new HashSet<string>(demands.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var demand in demands)
            demandedKeys.Add(demand.Key);

        long generation;
        var toStart = new List<(string Key, Track SampleTrack, CancellationTokenSource Cts)>();
        lock (_artworkGate)
        {
            if (_isShuttingDown) return;
            generation = _artworkGeneration;
            _demandedArtworkKeys.Clear();
            foreach (var key in demandedKeys)
                _demandedArtworkKeys.Add(key);

            CancelUndemandedArtworkLocked(demandedKeys);

            foreach (var demand in demands)
            {
                if (_inFlightArtworkByKey.ContainsKey(demand.Key))
                    continue;
                var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeToken);
                _inFlightArtworkByKey[demand.Key] = cts;
                toStart.Add((demand.Key, demand.SampleTrack, cts));
            }
        }

        foreach (var item in toStart)
        {
            var key = item.Key;
            var track = item.SampleTrack;
            var cts = item.Cts;
            _ = Task.Run(() => ResolveDemandItemAsync(key, track, generation, cts), cts.Token);
        }
    }

    private async Task ResolveDemandItemAsync(
        string key,
        Track sampleTrack,
        long generation,
        CancellationTokenSource cts)
    {
        var token = cts.Token;
        var entered = false;
        try
        {
            await _artworkConcurrency.WaitAsync(token);
            entered = true;

            if (IsStaleDemand(key, generation, token)) return;

            var resolved = await _resolveArtworkAsync(sampleTrack, token);
            if (resolved is null || IsStaleDemand(key, generation, token)) return;

            _artworkUpdates.Enqueue(() =>
            {
                if (IsStaleDemand(key, generation, token)) return;
                ApplyResolvedArtworkToDemandedRows(key, resolved);
            }, token);
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            _applicationLog.Write(
                ApplicationLogLevel.Warning,
                "artwork",
                "queue-resolution-item-failed",
                new Dictionary<string, object?> { ["track"] = sampleTrack.Path },
                exception);
        }
        finally
        {
            if (entered) _artworkConcurrency.Release();
            lock (_artworkGate)
            {
                if (_inFlightArtworkByKey.TryGetValue(key, out var current) && ReferenceEquals(current, cts))
                    _inFlightArtworkByKey.Remove(key);
            }
            cts.Dispose();
        }
    }

    private void ApplyResolvedArtworkToDemandedRows(string key, string artworkPath)
    {
        if (Queue.Count == 0) return;

        if (_currentEntryId is { } currentId && _rowsById.TryGetValue(currentId, out var currentRow)
            && QueueArtworkKey(currentRow.Track).Equals(key, StringComparison.OrdinalIgnoreCase))
        {
            currentRow.ArtworkPath = artworkPath;
        }

        if (_nextEntryId is { } nextId && _rowsById.TryGetValue(nextId, out var nextRow)
            && QueueArtworkKey(nextRow.Track).Equals(key, StringComparison.OrdinalIgnoreCase))
        {
            nextRow.ArtworkPath = artworkPath;
        }

        if (!_panelExpanded) return;

        var (start, end) = GetExpandedDemandBounds();
        for (var i = start; i <= end; i++)
        {
            var row = Queue[i];
            if (QueueArtworkKey(row.Track).Equals(key, StringComparison.OrdinalIgnoreCase))
                row.ArtworkPath = artworkPath;
        }
    }

    private List<(string Key, Track SampleTrack)> CollectArtworkDemands()
    {
        var demands = new List<(string Key, Track SampleTrack)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAddRow(QueueEntryViewModel? row)
        {
            if (row is null || row.ArtworkPath is not null) return;
            if (_resolvedArtwork.TryGetKnownPath(row.Track.Path, out var known))
            {
                if (known is not null) row.ArtworkPath = known;
                return;
            }

            var key = QueueArtworkKey(row.Track);
            if (seen.Add(key))
                demands.Add((key, row.Track));
        }

        // Priority 1 & 2: Active consumers (current and next) — retained even when collapsed.
        if (_currentEntryId is { } currentId && _rowsById.TryGetValue(currentId, out var currentRow))
            TryAddRow(currentRow);
        if (_nextEntryId is { } nextId && _rowsById.TryGetValue(nextId, out var nextRow))
            TryAddRow(nextRow);

        if (!_panelExpanded) return demands;

        // Priority 3: Visible / realized rows, then bounded look-ahead / look-behind.
        var (windowStart, windowEnd) = GetExpandedDemandBounds();
        if (_visibleStart >= 0 && _visibleEnd >= _visibleStart)
        {
            var visStart = Math.Clamp(_visibleStart, 0, Queue.Count - 1);
            var visEnd = Math.Clamp(_visibleEnd, visStart, Queue.Count - 1);
            for (var i = visStart; i <= visEnd; i++)
                TryAddRow(Queue[i]);
            for (var i = visEnd + 1; i <= windowEnd; i++)
                TryAddRow(Queue[i]);
            for (var i = visStart - 1; i >= windowStart; i--)
                TryAddRow(Queue[i]);
        }
        else
        {
            for (var i = windowStart; i <= windowEnd; i++)
                TryAddRow(Queue[i]);
        }

        return demands;
    }

    private (int Start, int End) GetExpandedDemandBounds()
    {
        if (Queue.Count == 0) return (0, -1);

        if (_visibleStart >= 0 && _visibleEnd >= _visibleStart)
        {
            var start = Math.Max(0, _visibleStart - LookBehindCount);
            var end = Math.Min(Queue.Count - 1, _visibleEnd + LookAheadCount);
            return (start, end);
        }

        var anchor = 0;
        if (_currentEntryId is { } cid && _rowsById.TryGetValue(cid, out var currentRow))
            anchor = Math.Clamp(currentRow.RawIndex, 0, Queue.Count - 1);
        return (Math.Max(0, anchor - LookBehindCount / 2), Math.Min(Queue.Count - 1, anchor + LookAheadCount));
    }

    private bool IsStaleDemand(string key, long generation, CancellationToken token)
    {
        if (token.IsCancellationRequested || _isShuttingDown) return true;
        lock (_artworkGate)
        {
            return generation != _artworkGeneration || !_demandedArtworkKeys.Contains(key);
        }
    }

    private void CancelAllArtwork()
    {
        lock (_artworkGate)
        {
            _artworkGeneration++;
            _demandedArtworkKeys.Clear();
            foreach (var cts in _inFlightArtworkByKey.Values)
                CancelSafe(cts);
            _inFlightArtworkByKey.Clear();
        }
    }

    private void CancelUndemandedArtwork(HashSet<string> demandedKeys)
    {
        lock (_artworkGate)
        {
            _demandedArtworkKeys.Clear();
            CancelUndemandedArtworkLocked(demandedKeys);
        }
    }

    private void CancelUndemandedArtworkLocked(HashSet<string> demandedKeys)
    {
        if (_inFlightArtworkByKey.Count == 0) return;
        List<string>? toCancel = null;
        foreach (var key in _inFlightArtworkByKey.Keys)
        {
            if (!demandedKeys.Contains(key))
            {
                toCancel ??= [];
                toCancel.Add(key);
            }
        }
        if (toCancel is null) return;
        foreach (var key in toCancel)
        {
            if (_inFlightArtworkByKey.Remove(key, out var cts))
                CancelSafe(cts);
        }
    }

    private static void CancelSafe(CancellationTokenSource cts)
    {
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    // Key by media file identity (not artist+album text) so distinct releases
    // with identical artist/album metadata preserve their own covers.
    internal static string QueueArtworkKey(Track track) => track.EffectiveMediaPath;

    private void AdjustRemainingForDuration(Track track, int sign)
    {
        if (track.Duration > TimeSpan.Zero)
        {
            var next = _remainingKnownDuration + TimeSpan.FromTicks(track.Duration.Ticks * sign);
            _remainingKnownDuration = next < TimeSpan.Zero ? TimeSpan.Zero : next;
        }
        else
        {
            _unknownUpcomingDurationCount = Math.Max(0, _unknownUpcomingDurationCount + sign);
        }
    }

    private void RecalculateUpcomingMetrics()
    {
        var duration = TimeSpan.Zero;
        var unknown = 0;

        if (_queue.Items.Count > 0)
        {
            if (_queue.Shuffle)
            {
                foreach (var id in _shuffleSlotById.Keys)
                {
                    var entry = _queue.GetEntry(id);
                    if (entry is null) continue;
                    if (entry.Track.Duration > TimeSpan.Zero)
                        duration += entry.Track.Duration;
                    else
                        unknown++;
                }
            }
            else
            {
                var start = _linearCurrentIndex < 0 ? 0 : _linearCurrentIndex + 1;
                for (var i = start; i < _queue.Items.Count; i++)
                {
                    var track = _queue.Items[i].Track;
                    if (track.Duration > TimeSpan.Zero)
                        duration += track.Duration;
                    else
                        unknown++;
                }
            }
        }

        _remainingKnownDuration = duration;
        _unknownUpcomingDurationCount = unknown;
    }

    private void NotifySummaryIfChanged()
    {
        var total = _queue.Items.Count;
        var upcoming = _queue.UpcomingCount;
        var repeatMode = _queue.RepeatMode;
        var shuffle = _queue.Shuffle;
        if (total == _lastReportedTotalCount
            && upcoming == _lastReportedUpcomingCount
            && _remainingKnownDuration == _lastReportedRemainingDuration
            && _unknownUpcomingDurationCount == _lastReportedUnknownCount
            && repeatMode == _lastReportedRepeatMode
            && shuffle == _lastReportedShuffle)
        {
            return;
        }

        _lastReportedTotalCount = total;
        _lastReportedUpcomingCount = upcoming;
        _lastReportedRemainingDuration = _remainingKnownDuration;
        _lastReportedUnknownCount = _unknownUpcomingDurationCount;
        _lastReportedRepeatMode = repeatMode;
        _lastReportedShuffle = shuffle;
        SummaryChanged?.Invoke(this, EventArgs.Empty);
    }

    private void UpdateIsCurrentEntryOffscreen()
    {
        var offscreen = false;
        if (_panelExpanded
            && _currentEntryId is { } cid
            && _rowsById.TryGetValue(cid, out var curRow)
            && _visibleStart >= 0
            && _visibleEnd >= _visibleStart
            && Queue.Count > 1)
        {
            var idx = curRow.RawIndex;
            offscreen = idx < _visibleStart || idx > _visibleEnd;
        }

        if (_isCurrentEntryOffscreen == offscreen) return;
        _isCurrentEntryOffscreen = offscreen;
        OffscreenStateChanged?.Invoke(this, EventArgs.Empty);
    }

    internal static string FormatQueueSummary(
        int totalCount,
        int upcomingCount,
        TimeSpan remainingKnownDuration,
        int unknownUpcomingDurationCount,
        RepeatMode repeatMode,
        bool shuffle,
        bool stopAfterCurrent,
        bool stopAfterQueue)
    {
        if (totalCount <= 0)
            return "Empty";

        if (upcomingCount <= 0)
        {
            if (stopAfterCurrent)
                return "0 upcoming · stopping";
            if (repeatMode == RepeatMode.One)
                return "Repeating current";
            if (repeatMode == RepeatMode.All && totalCount > 1)
                return "Last in pass · loops";
            return totalCount == 1 ? "1 track" : "End of queue";
        }

        var countText = upcomingCount == 1 ? "1 upcoming" : $"{upcomingCount:N0} upcoming";
        if (remainingKnownDuration > TimeSpan.Zero)
        {
            var durationText = remainingKnownDuration.TotalHours >= 1
                ? $"{(int)remainingKnownDuration.TotalHours}:{remainingKnownDuration.Minutes:D2}:{remainingKnownDuration.Seconds:D2}"
                : $"{remainingKnownDuration.Minutes}:{remainingKnownDuration.Seconds:D2}";
            if (unknownUpcomingDurationCount > 0)
                durationText += "+";
            countText = $"{countText} · {durationText}";
        }

        if (stopAfterQueue)
            return $"{countText} · stops after";
        if (shuffle)
            return $"{countText} · shuffled";
        return countText;
    }

    private static readonly HashSet<string> EmptyStringSet = new(StringComparer.OrdinalIgnoreCase);

    public void Dispose()
    {
        Shutdown();
        _artworkConcurrency.Dispose();
    }
}
