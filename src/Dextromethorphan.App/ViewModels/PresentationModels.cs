using Dextromethorphan.Core.Models;

namespace Dextromethorphan.App.ViewModels;

public sealed class LibraryCardViewModel : ObservableObject
{
    private string? _artworkPath;
    private bool _isSelected;

    public required string Kind { get; init; }
    public required string Key { get; init; }
    public required string Title { get; init; }
    public string Subtitle { get; init; } = "";
    public string Detail { get; init; } = "";
    public long? PlaylistId { get; init; }
    public IReadOnlyList<int> TrackIndexes { get; init; } = [];
    public required int TrackCount { get; init; }
    public Track? RepresentativeTrack { get; init; }
    public string Initial => string.IsNullOrWhiteSpace(Title) ? "?" : Title[..1].ToUpperInvariant();
    public string CountText => TrackCount == 1 ? "1 track" : $"{TrackCount:N0} tracks";
    public string? ArtworkPath { get => _artworkPath; set => Set(ref _artworkPath, value); }
    public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value); }
}

/// <summary>
/// One gallery row. Switching between albums, artists and genres refills the rows already on
/// screen, so WPF rebinds their cards instead of building every sleeve again.
/// </summary>
public sealed class GalleryRowViewModel(int startIndex, IReadOnlyList<LibraryCardViewModel> cards) : ObservableObject
{
    private int _startIndex = startIndex;
    private IReadOnlyList<LibraryCardViewModel> _cards = cards;
    public int StartIndex { get => _startIndex; private set => Set(ref _startIndex, value); }
    public IReadOnlyList<LibraryCardViewModel> Cards { get => _cards; private set => Set(ref _cards, value); }

    internal void Refill(GalleryRowViewModel row)
    {
        StartIndex = row.StartIndex;
        Cards = row.Cards;
    }
}

internal interface IQueueRowContext
{
    int GetIndex(QueueEntryViewModel row);
    int GetPlaybackIndex(QueueEntryViewModel row);
}

public sealed class QueueEntryViewModel : ObservableObject
{
    private QueueEntry _entry;
    private int _index;
    private int _playbackIndex;
    private bool _isPast;
    private bool _isNext;
    private bool _canReorder;
    private string? _playbackError;
    private string? _artworkPath;
    private IQueueRowContext? _context;

    public QueueEntryViewModel(
        QueueEntry entry,
        string? artworkPath,
        int index = 0,
        int playbackIndex = -1,
        bool isPast = false,
        bool isNext = false,
        string? playbackError = null)
    {
        _entry = entry;
        _artworkPath = artworkPath;
        _index = index;
        _playbackIndex = playbackIndex;
        _isPast = isPast;
        _isNext = isNext;
        _canReorder = playbackIndex > 0;
        _playbackError = playbackError;
    }

    internal int RawIndex
    {
        get => _index;
        set => _index = value;
    }

    internal void AttachContext(IQueueRowContext? context) => _context = context;

    internal void Update(
        QueueEntry entry,
        int index,
        int playbackIndex,
        bool isPast,
        bool isNext,
        string? playbackError,
        IQueueRowContext? context = null)
    {
        var previousTrack = _entry.Track;
        var previousPlaying = _entry.IsPlaying;
        var previousHasError = HasPlaybackError;
        var previousSecondary = SecondaryText;
        var previousStateDesc = PlaybackStateDescription;
        var previousIndex = _index;
        var previousPlaybackIndex = _playbackIndex;

        var entryChanged = !ReferenceEquals(_entry, entry) && _entry != entry;
        _entry = entry;
        _context = context;
        _index = index;
        _playbackIndex = playbackIndex;
        var isPastChanged = _isPast != isPast;
        _isPast = isPast;
        var isNextChanged = _isNext != isNext;
        _isNext = isNext;
        var canReorder = playbackIndex > 0;
        var canReorderChanged = _canReorder != canReorder;
        _canReorder = canReorder;
        var errorChanged = !string.Equals(_playbackError, playbackError, StringComparison.Ordinal);
        _playbackError = playbackError;

        if (entryChanged) Raise(nameof(Entry));
        if (!ReferenceEquals(previousTrack, entry.Track)) Raise(nameof(Track));
        if (previousPlaying != entry.IsPlaying) Raise(nameof(IsPlaying));
        if (previousIndex != index) Raise(nameof(Index));
        if (previousPlaybackIndex != playbackIndex) Raise(nameof(PlaybackIndex));
        if (isPastChanged) Raise(nameof(IsPast));
        if (isNextChanged) Raise(nameof(IsNext));
        if (canReorderChanged) Raise(nameof(CanReorder));
        if (errorChanged) Raise(nameof(PlaybackError));
        if (previousHasError != HasPlaybackError) Raise(nameof(HasPlaybackError));
        if (!string.Equals(previousSecondary, SecondaryText, StringComparison.Ordinal)) Raise(nameof(SecondaryText));
        var stateChanged = previousStateDesc != PlaybackStateDescription;
        if (stateChanged) Raise(nameof(PlaybackStateDescription));

        // A reorder can visit every row. Let the bindings format the labels only
        // when their displayed content changes, including on offscreen rows.
        var labelChanged = stateChanged || (!ReferenceEquals(previousTrack, entry.Track) &&
            (previousTrack.Title != Track.Title || previousTrack.DisplayArtist != Track.DisplayArtist ||
             (previousTrack.Duration != Track.Duration && previousTrack.DurationText != Track.DurationText)));
        if (labelChanged) Raise(nameof(AutomationName));
        if (HasPlaybackError ? errorChanged : previousHasError || labelChanged) Raise(nameof(ToolTipText));
    }

    public QueueEntry Entry => _entry;
    public Track Track => _entry.Track;
    public bool IsPlaying => _entry.IsPlaying;
    public int Index => _context?.GetIndex(this) ?? _index;
    public int PlaybackIndex => _context?.GetPlaybackIndex(this) ?? _playbackIndex;
    public bool IsPast => _isPast;
    public bool IsNext => _isNext;
    public bool CanReorder => _canReorder;
    public bool HasPlaybackError => !string.IsNullOrWhiteSpace(_playbackError);
    public string? PlaybackError => _playbackError;
    public string SecondaryText => HasPlaybackError
        ? _playbackError!
        : Track.DisplayArtist;
    public string PlaybackStateDescription => IsPlaying
        ? "Currently playing"
        : IsPast
            ? "Previously played"
        : IsNext
            ? "Plays next"
            : "Queued for later";
    public string AutomationName =>
        $"{PlaybackStateDescription}. {Track.Title} by {Track.DisplayArtist}, {Track.DurationText}";
    public string ToolTipText => HasPlaybackError
        ? $"Playback error: {_playbackError}"
        : AutomationName;
    public string? ArtworkPath { get => _artworkPath; set => Set(ref _artworkPath, value); }
    public override string ToString() => AutomationName;
}

public sealed record QueueHistoryEntryViewModel(
    Track Track,
    DateTimeOffset PlayedAt)
{
    public string PlayedAtText => PlayedAt.ToLocalTime().ToString("t");
}

public sealed class LyricLineViewModel(LyricLine line, bool isSynced = true) : ObservableObject
{
    private bool _isActive;
    private bool _isPast;
    private bool _isPrevious;
    private bool _isNext;
    private readonly bool _canIndexWords = HasOrderedWords(line.Words);
    private int _startedWords;
    private bool? _settledWords = false;
    public LyricLine Line { get; } = line;
    public string Text => Line.Text;
    public LyricLineRole Role => Line.Role;
    public bool IsSecondary => Role is LyricLineRole.Translation or LyricLineRole.Romanization;
    public bool IsInstrumental => Role == LyricLineRole.Instrumental;
    public bool IsSynced { get; } = isSynced;
    public bool CanSeek => IsSynced;
    public IReadOnlyList<LyricWordViewModel> Words { get; } = line.Words.Select(word => new LyricWordViewModel(word)).ToArray();
    public bool HasWords => Words.Count > 0;
    public string TimestampText => IsSynced ? FormatTime(Line.Start) : "";
    public bool IsActive { get => _isActive; set => Set(ref _isActive, value); }
    public bool IsPast { get => _isPast; private set => Set(ref _isPast, value); }
    public bool IsPrevious { get => _isPrevious; set => Set(ref _isPrevious, value); }
    public bool IsNext { get => _isNext; set => Set(ref _isNext, value); }

    public void UpdatePosition(TimeSpan position, bool animateWords = true)
    {
        if (!IsSynced) return;
        IsActive = Line.IsActive(position);
        IsPast = !IsActive && Line.Start < position;
        if (!IsActive)
        {
            SettleWords(IsPast);
            return;
        }

        _settledWords = null;
        if (!_canIndexWords)
        {
            foreach (var word in Words) word.UpdatePosition(position, animateWords);
            return;
        }

        var low = 0;
        var high = Words.Count;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (Line.Words[middle].Start < position) low = middle + 1;
            else high = middle;
        }
        SetStartedWords(low, position, animateWords);
    }

    internal void SetInactive(bool past)
    {
        IsActive = false;
        IsPast = past;
        SettleWords(past);
    }

    private void SettleWords(bool past)
    {
        if (_settledWords == past) return;
        _settledWords = past;
        if (_canIndexWords) SetStartedWords(past ? Words.Count : 0, null, false);
        else foreach (var word in Words) word.SetProgress(past ? 1 : 0);
    }

    private void SetStartedWords(int count, TimeSpan? position, bool animate)
    {
        if (_startedWords < count)
        {
            if (_startedWords > 0) Words[_startedWords - 1].SetProgress(1);
            for (var index = _startedWords; index < count - 1; index++) Words[index].SetProgress(1);
        }
        else
        {
            for (var index = count; index < _startedWords; index++) Words[index].SetProgress(0);
        }

        if (count > 0)
        {
            var current = Words[count - 1];
            if (position is { } time) current.UpdatePosition(time, animate);
            else current.SetProgress(1);
        }
        _startedWords = count;
    }

    private static bool HasOrderedWords(IReadOnlyList<LyricWord> words)
    {
        for (var index = 1; index < words.Count; index++)
        {
            var previous = words[index - 1];
            var start = words[index].Start;
            if (previous.Start > start || previous.End is { } end && end > start) return false;
        }
        return true;
    }

    private static string FormatTime(TimeSpan time) => time.ToString(time.TotalHours >= 1 ? @"h\:mm\:ss" : @"m\:ss");
}

public sealed class LyricWordViewModel(LyricWord word) : ObservableObject
{
    private double _progress;
    public string Text => word.Text;
    public double Progress { get => _progress; private set => Set(ref _progress, value); }
    internal void SetProgress(double value) => Progress = value;

    public void UpdatePosition(TimeSpan position, bool animate = true)
    {
        if (position <= word.Start) { Progress = 0; return; }
        if (!animate || word.End is not { } end || end <= word.Start) { Progress = 1; return; }
        Progress = Math.Clamp((position - word.Start).TotalMilliseconds / (end - word.Start).TotalMilliseconds, 0, 1);
    }
}
