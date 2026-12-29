using System.Runtime.CompilerServices;
using Dextromethorphan.Core.Abstractions;
using Dextromethorphan.Core.Models;

namespace Dextromethorphan.App.ViewModels;

internal interface IPlaybackLifecycleHost
{
    Track? CurrentTrack { get; }
    bool IsUserSeeking { get; }
    string CurrentView { get; }
    string CurrentArtist { get; }
    bool StopAfterCurrent { get; }
    bool StopAfterQueue { get; }
    string StopModeText { get; }
    AudioDiagnostics? LatestDiagnostics { get; set; }
    void SyncListeningPresence(PlaybackSnapshot snapshot) { }
    bool HasPreviousTrack();
    bool HasNextTrack();
    bool HasAutomaticQueueSuccessor();
    bool TryGetResolvedArtwork(string path, out string? artwork);
    void SetPresentedTrack(Track? track, bool notifyNowPlayingView);
    void SetPlaybackPresentation(
        PlaybackState state,
        bool durationChanged,
        TimeSpan duration,
        bool updatePosition,
        TimeSpan position,
        string? error);
    void ClearStopModes();
    void ClearPlaybackFailure(string path);
    void RecordPlaybackFailure(string path, string message);
    void RefreshQueueView();
    void RecordQueueHistory(Track track);
    void ApplyTrackPlaybackSettings(Track track);
    AudioPlaybackOptions CurrentPlaybackOptions(Track? track = null);
    Task<string?> ResolveArtworkAsync(Track track, CancellationToken cancellationToken);
    void ApplyTransitionedArtwork(Track track, string artwork);
    Task LoadBookmarksAsync(Track track, CancellationToken cancellationToken, Func<bool>? isStillCurrent = null);
    Task LoadLyricsAsync(Track track, CancellationToken cancellationToken, Func<bool>? isStillCurrent = null);
    Task CommitSeekAsync(double seconds);
    void ShowNotice(string message, ToastSeverity severity = ToastSeverity.Information);
    void SetStatusText(string text);
    void RaiseDiagnosticProperties(IReadOnlyList<string> propertyNames);
    string GetDiagnosticHeadline(AudioDiagnostics? diagnostics);
    string GetDiagnosticMode(AudioDiagnostics? diagnostics);
    string GetDiagnosticSource(AudioDiagnostics? diagnostics);
    string GetDiagnosticOutput(AudioDiagnostics? diagnostics);
    string GetDiagnosticDecoder(AudioDiagnostics? diagnostics);
    int DiagnosticBufferMilliseconds { get; }
    string GetDiagnosticEndpoint(AudioDiagnostics? diagnostics);
    string GetDiagnosticTiming(AudioDiagnostics? diagnostics);
    string GetDiagnosticReason(AudioDiagnostics? diagnostics);
}

internal sealed class PlaybackLifecycleCoordinator : IDisposable
{
    // The decoder receives a unique immutable Track per staged occurrence. Both WASAPI
    // pipelines return that exact object on promotion, even for two copies of one file.
    private sealed record PreloadTicket(Guid Source, Guid Target, long LoadEpoch);
    private sealed record PreloadKey(Guid? Source, Guid? Target, string? Path);
    private sealed record LoadOwner(Guid EntryId);
    private readonly ConditionalWeakTable<Track, LoadOwner> _loadOwners = new();
    private readonly ConditionalWeakTable<Track, PreloadTicket> _preloadTickets = new();
    private readonly SemaphoreSlim _preloadGate = new(1, 1);
    private PreloadKey? _requestedPreload;
    private Track? _unheardPreparedTrack;
    private long _loadEpoch;
    private bool _committingAutomaticAdvance;

    private Track? AdvanceAtBoundary()
    {
        _committingAutomaticAdvance = true;
        try { return _queue.Advance(); }
        finally { _committingAutomaticAdvance = false; }
    }

    private static readonly TimeSpan MediaTimelineInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan MediaSeekJumpTolerance = TimeSpan.FromSeconds(1.5);

    private readonly IAudioEngine _audio;
    private readonly IPlaybackQueue _queue;
    private readonly ISleepTimerService _sleepTimer;
    private readonly ISettingsService _settings;
    private readonly ILibraryRepository _repository;
    private readonly ISystemMediaTransportService _systemMedia;
    private readonly IApplicationLog _log;
    private readonly IUiDispatcher _ui;
    private readonly BackgroundTaskCoordinator _tasks;
    private readonly IPlaybackLifecycleHost _host;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly CancellationToken _lifetimeToken;

    private readonly object _transitionGate = new();
    private readonly object _logGate = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, Task> _activeChangeTracks = new();
    private TransitionCtsState? _activeTransition;
    private string? _activeManualTrackPath;
    private long _generation;
    private long _changeTrackTaskId;
    private long _presentationVersion;
    private volatile bool _shuttingDown;
    private volatile bool _disposed;

    private PlaybackState? _lastLoggedPlaybackState;
    private string? _lastLoggedTrackPath;
    private string? _lastLoggedAudioError;

    // Last-presented snapshot state for diffing AudioOnStateChanged notifications (UI-thread owned).
    private Track? _lastRawTrack;
    private Track? _lastMetadataSource;
    private Track? _shownRawTrack;
    private AudioFormatInfo? _lastSourceFormat;
    private string? _lastResolvedArtwork;
    // A queue/media refresh can resolve the next snapshot before StateChanged reaches the UI.
    // This value belongs to the resolver inputs above, not to the last UI notification.
    private Track? _resolvedTrack;
    private TimeSpan? _lastPresentedDuration;
    private DiagnosticPresentationKey? _lastDiagnosticsKey;
    private MediaPresentationKey? _lastMediaKey;
    private TimeSpan _lastMediaPosition;
    private DateTimeOffset _lastMediaUpdateUtc;
    private bool _hasMediaTimelineUpdate;

    public PlaybackLifecycleCoordinator(
        IAudioEngine audio,
        IPlaybackQueue queue,
        ISleepTimerService sleepTimer,
        ISettingsService settings,
        ILibraryRepository repository,
        ISystemMediaTransportService systemMedia,
        IApplicationLog log,
        IUiDispatcher ui,
        BackgroundTaskCoordinator tasks,
        IPlaybackLifecycleHost host,
        CancellationToken lifetimeToken,
        Func<DateTimeOffset>? utcNow = null)
    {
        _audio = audio;
        _queue = queue;
        _sleepTimer = sleepTimer;
        _settings = settings;
        _repository = repository;
        _systemMedia = systemMedia;
        _log = log;
        _ui = ui;
        _tasks = tasks;
        _host = host;
        _lifetimeToken = lifetimeToken;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    }

    public long CurrentGeneration => Volatile.Read(ref _generation);

    public void BeginShutdown()
    {
        _shuttingDown = true;
        InvalidateActiveTransition();
    }

    public void InvalidateActiveTransition()
    {
        TransitionCtsState? previous;
        lock (_transitionGate)
        {
            Interlocked.Increment(ref _generation);
            _activeManualTrackPath = null;
            previous = _activeTransition;
            _activeTransition = null;
        }

        previous?.CancelAndRelease();
    }

    internal Task UnloadQueueAsync(CancellationToken token)
    {
        InvalidateActiveTransition();
        Interlocked.Exchange(ref _unheardPreparedTrack, null);
        return _audio.UnloadAsync(token);
    }

    public void HandleStateChanged(PlaybackSnapshot snapshot, bool forceTimelineSync = false)
    {
        if (_shuttingDown || _disposed) return;

        var version = Interlocked.Increment(ref _presentationVersion);
        LogPlaybackStateChangeIfNeeded(snapshot);

        _ui.Post(() =>
        {
            if (_shuttingDown || _disposed) return;
            if (version != Volatile.Read(ref _presentationVersion)) return;

            ApplyStateSnapshotOnUi(snapshot, forceTimelineSync);
        });
    }

    public void RefreshDiagnosticsPresentation()
    {
        if (_shuttingDown || _disposed) return;
        _ui.Post(() =>
        {
            if (_shuttingDown || _disposed) return;
            var diagnostics = _audio.Diagnostics;
            _host.LatestDiagnostics = diagnostics;
            SyncDiagnosticsOnUi(diagnostics);
        });
    }

    public void SyncMediaForQueueChange()
    {
        if (_shuttingDown || _disposed) return;
        _ui.Post(() =>
        {
            if (_shuttingDown || _disposed) return;
            var snapshot = _audio.Snapshot;
            var presentedTrack = ResolvePresentedTrack(snapshot);
            SyncSystemMediaOnUi(
                snapshot with { Track = presentedTrack },
                _host.HasPreviousTrack(),
                _host.HasNextTrack(),
                forceTimelineSync: false);
        });
    }

    public void EnqueueTrackTransitioned(TrackTransitionedEventArgs e)
    {
        if (_shuttingDown || _disposed) return;
        _ = _tasks.RunTracked(
            "audio",
            "track-transition",
            ct => _ui.InvokeAsync(() => HandleTrackTransitionedOnUiAsync(e), ct).Unwrap());
    }

    public void EnqueuePlaybackEnded()
    {
        if (_shuttingDown || _disposed) return;
        var expectedGeneration = CurrentGeneration;
        _ = _tasks.RunTracked(
            "audio",
            "playback-ended",
            ct => _ui.InvokeAsync(() => HandlePlaybackEndedOnUiAsync(expectedGeneration), ct).Unwrap());
    }

    public void RequestPlay(string operation) =>
        _tasks.RunTracked("audio", operation, ResumeAsync);

    internal async Task ResumeAsync(CancellationToken token)
    {
        if (!_ui.CheckAccess())
        {
            await _ui.InvokeAsync(() => ResumeAsync(token), token).Unwrap();
            return;
        }
        if (_queue.CurrentEntry is null) return; // a stopped/retiring decoder is not a queue item
        // An explicit play during a pending load belongs to that occurrence, not the outgoing file.
        if (OverridePendingTransport(PlaybackState.Playing)) return;
        if (_queue.CurrentEntry is { } current && !IsAudibleOccurrence(current, _audio.Snapshot.Track))
        {
            await ChangeTrackAsync(current.Track);
            return;
        }
        var prepared = _unheardPreparedTrack;
        await _audio.PlayAsync(token);
        // Removing a paused item may have prepared its successor without an actual play.
        // Only the first successful explicit start should enter history and increment its count.
        if (prepared is null || !ReferenceEquals(_audio.Snapshot.Track, prepared) ||
            _audio.Snapshot.State != PlaybackState.Playing ||
            !ReferenceEquals(Interlocked.CompareExchange(ref _unheardPreparedTrack, null, prepared), prepared))
            return;
        _host.RecordQueueHistory(prepared);
        if (prepared.Id > 0)
            await _tasks.RunTracked("audio", "record-first-prepared-play", ct => _repository.RecordPlayAsync(prepared.Id, ct));
    }

    public void RequestPause(string operation) =>
        _tasks.RunTracked("audio", operation, PauseAsync);

    internal async Task PauseAsync(CancellationToken token)
    {
        if (!_ui.CheckAccess())
        {
            await _ui.InvokeAsync(() => PauseAsync(token), token).Unwrap();
            return;
        }
        OverridePendingTransport(PlaybackState.Paused);
        await _audio.PauseAsync(token);
    }

    internal PlaybackState? PendingQueueTransport
    {
        get
        {
            lock (_transitionGate) return _activeTransition?.PendingTransport;
        }
    }

    private bool OverridePendingTransport(PlaybackState intent)
    {
        lock (_transitionGate)
        {
            if (_activeTransition?.PendingTransport is null) return false;
            _activeTransition.PendingTransport = intent;
            return true;
        }
    }

    public void RequestStop(string operation)
    {
        InvalidateActiveTransition();
        _tasks.RunTracked("audio", operation, ct => _audio.StopAsync(ct));
    }

    public void RequestSeek(double seconds, string operation)
    {
        if (_shuttingDown || _disposed) return;
        _tasks.RunTracked(
            "audio",
            operation,
            ct => _ui.InvokeAsync(() => _host.CommitSeekAsync(seconds), ct).Unwrap());
    }

    // Source IDs live only in this process. Never serialize them or alter Track equality.
    internal Track BindLoadedOccurrence(Track track)
    {
        if (_queue.CurrentEntry is not { } entry || !string.Equals(entry.Track.Path, track.Path, StringComparison.OrdinalIgnoreCase))
            return track;
        var file = track with { };
        _loadOwners.Add(file, new(entry.Id));
        return file;
    }

    internal bool IsAudibleOccurrence(QueueEntry? entry, Track? file)
    {
        if (entry is null || file is null) return false;
        if (_preloadTickets.TryGetValue(file, out var staged)) return staged.Target == entry.Id;
        if (_loadOwners.TryGetValue(file, out var loaded)) return loaded.EntryId == entry.Id;
        // Engines which do not preserve the supplied object can still match by file.
        return string.Equals(entry.Track.Path, file.Path, StringComparison.OrdinalIgnoreCase);
    }

    private QueueEntry? AutomaticSuccessor() =>
        _host.StopAfterCurrent || _host.StopAfterQueue && !_host.HasAutomaticQueueSuccessor()
            ? null : _queue.PeekSuccessor();

    public Task RefreshQueuedTransitionAsync(bool force = false, CancellationToken cancellationToken = default)
    {
        if (!_ui.CheckAccess())
            return _ui.InvokeAsync(() => RefreshQueuedTransitionAsync(force, cancellationToken), cancellationToken).Unwrap();
        if (_shuttingDown || _disposed || cancellationToken.IsCancellationRequested) return Task.CompletedTask;
        if (!force && _committingAutomaticAdvance) return Task.CompletedTask;
        var current = _queue.CurrentEntry;
        // A selection/clear can precede a manual Load. Never attach its proposed successor
        // to the outgoing file. The successful Load/promotion always stages again (force).
        var audible = _audio.Snapshot.Track;
        var matchesAudio = IsAudibleOccurrence(current, audible) || force && audible is null;
        var next = matchesAudio ? AutomaticSuccessor() : null;
        var key = new PreloadKey(matchesAudio ? current?.Id : null, next?.Id, next?.Track.Path);
        var previous = _requestedPreload;
        if (!force && (key == previous || previous is null && next is null)) return Task.CompletedTask;
        _requestedPreload = key;
        var file = next is not null ? next.Track with { } : null;
        if (file is not null && current is not null && next is not null)
            _preloadTickets.Add(file, new(current.Id, next.Id, Volatile.Read(ref _loadEpoch)));

        return _tasks.RunLatest("queue-next", "audio", "predecode-next", async slotToken =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(slotToken, cancellationToken);
            var ct = linked.Token;
            try
            {
                await _preloadGate.WaitAsync(ct);
                try
                {
                    // The change is effective immediately: discard the old stream before
                    // opening its replacement. An older decode cannot overwrite a newer one.
                    if (file is null || previous?.Target is not null && previous != key)
                        await _audio.QueueNextAsync(null, ct);
                    if (file is not null)
                        await Task.Run(() => _audio.QueueNextAsync(file, ct), ct);
                }
                finally { _preloadGate.Release(); }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception exception)
            {
                _log.Write(ApplicationLogLevel.Warning, "audio", "predecode-next-failed",
                    new Dictionary<string, object?> { ["path"] = file?.Path }, exception);
                await _ui.InvokeAsync(() =>
                {
                    if (!ReferenceEquals(_requestedPreload, key) || _shuttingDown) return;
                    _requestedPreload = null; // allow retry on the next edit or explicit load
                    _host.SetStatusText($"Could not preload next track · {exception.GetBaseException().Message}");
                }, CancellationToken.None);
            }
        });
    }

    public async Task WaitForActiveTransitionsAsync(TimeSpan timeout)
    {
        var pending = _activeChangeTracks.Values.ToArray();
        if (pending.Length == 0) return;
        try
        {
            await Task.WhenAll(pending).WaitAsync(timeout);
        }
        catch (TimeoutException exception)
        {
            _log.Write(
                ApplicationLogLevel.Warning,
                "shutdown",
                "playback-transition-timeout",
                new Dictionary<string, object?> { ["pendingCount"] = pending.Length },
                exception);
        }
        catch (OperationCanceledException) { }
    }

    public Task ChangeTrackAsync(Track? track, HashSet<string>? failedPaths = null) =>
        ChangeTrackAsync(track, failedPaths, PlaybackState.Playing);

    internal Task PrepareQueueCursorAsync(Track track, bool paused) =>
        ChangeTrackAsync(track, null, paused ? PlaybackState.Paused : PlaybackState.Stopped);

    private async Task ChangeTrackAsync(Track? track, HashSet<string>? failedPaths, PlaybackState intent)
    {
        if (track is null || _shuttingDown || _disposed) return;

        if (!_ui.CheckAccess())
        {
            await _ui.InvokeAsync(() => ChangeTrackAsync(track, failedPaths, intent), _lifetimeToken).Unwrap();
            return;
        }

        var id = Interlocked.Increment(ref _changeTrackTaskId);
        Interlocked.Increment(ref _loadEpoch);
        var lease = BeginTransition(manualTrackPath: track.Path);
        _unheardPreparedTrack = null;
        var run = RunChangeTrackCoreAsync(track, lease, failedPaths, intent);
        if (!run.IsCompleted)
        {
            _activeChangeTracks[id] = run;
            _ = run.ContinueWith(
                static (_, state) =>
                {
                    if (state is ValueTuple<PlaybackLifecycleCoordinator, long> entry)
                        entry.Item1._activeChangeTracks.TryRemove(entry.Item2, out Task? _);
                },
                (this, id),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        await run;
    }

    private async Task RunChangeTrackCoreAsync(Track track, TransitionLease lease, HashSet<string>? failedPaths, PlaybackState intent)
    {
        try
        {
            await ChangeTrackWithLeaseAsync(track, lease, failedPaths, intent);
        }
        catch (OperationCanceledException) when (IsCancellationOrShutdown(lease)) { }
        finally
        {
            ReleaseTransition(lease);
        }
    }

    private async Task HandleTrackTransitionedOnUiAsync(TrackTransitionedEventArgs e)
    {
        if (_shuttingDown || _disposed) return;

        var currentQueueTrack = _queue.Current;
        if (_preloadTickets.TryGetValue(e.Current, out var ticket))
        {
            if (ticket.LoadEpoch != Volatile.Read(ref _loadEpoch) || ticket.Source != _queue.CurrentEntryId)
                return; // an explicit selection/load won while the audio-thread notification was queued
            if (AutomaticSuccessor()?.Id != ticket.Target)
            {
                // Boundary and edit crossed. This event identifies what REALLY started, not
                // necessarily what the edited queue now wants. Never advance to C while hearing B.
                // Ignore a superseded notification when its stream is no longer active.
                if (!ReferenceEquals(_audio.Snapshot.Track, e.Current)) return;
                var terminal = AutomaticSuccessor() is null;
                await HandlePlaybackEndedOnUiAsync(CurrentGeneration);
                if (terminal && !_shuttingDown && ticket.LoadEpoch == Volatile.Read(ref _loadEpoch) &&
                    ticket.Source == _queue.CurrentEntryId && ReferenceEquals(_audio.Snapshot.Track, e.Current))
                    await ParkAtQueueCursorAsync();
                return;
            }
        }
        string? activeManualTarget;
        lock (_transitionGate)
            activeManualTarget = _activeManualTrackPath;

        if (currentQueueTrack is not null)
        {
            var matchesPrevious = currentQueueTrack.Path.Equals(e.Previous.Path, StringComparison.OrdinalIgnoreCase);
            var matchesCurrent = currentQueueTrack.Path.Equals(e.Current.Path, StringComparison.OrdinalIgnoreCase);
            if (!matchesPrevious && !matchesCurrent)
            {
                _log.Write(
                    ApplicationLogLevel.Information,
                    "audio",
                    "stale-track-transition-ignored",
                    new Dictionary<string, object?>
                    {
                        ["previous"] = e.Previous.Path,
                        ["eventCurrent"] = e.Current.Path,
                        ["queueCurrent"] = currentQueueTrack.Path
                    });
                return;
            }

            if (ticket is null && matchesCurrent
                && activeManualTarget is not null
                && activeManualTarget.Equals(e.Current.Path, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        var lease = BeginTransition();
        try
        {
            _sleepTimer.NotifyTrackEnded();
            if (currentQueueTrack is null || currentQueueTrack.Path.Equals(e.Previous.Path, StringComparison.OrdinalIgnoreCase))
                AdvanceAtBoundary();

            _host.ClearPlaybackFailure(e.Current.Path);
            _host.RecordQueueHistory(e.Current);
            _host.ApplyTrackPlaybackSettings(e.Current);

            var options = _host.CurrentPlaybackOptions(e.Current);
            try
            {
                await _audio.SetPlaybackOptionsAsync(options, lease.Token);
            }
            catch (OperationCanceledException) when (IsCancellationOrShutdown(lease)) { return; }
            catch (Exception exception)
            {
                await ObserveTransitionStepFailureAsync("transition-options-failed", "Playback options failed", e.Current, exception, lease);
            }
            if (!IsCurrent(lease)) return;

            if (e.Current.Id > 0)
            {
                try
                {
                    await _repository.RecordPlayAsync(e.Current.Id, lease.Token);
                }
                catch (OperationCanceledException) when (IsCancellationOrShutdown(lease)) { return; }
                catch (Exception exception)
                {
                    await ObserveTransitionStepFailureAsync("record-play-failed", "Could not record play count", e.Current, exception, lease);
                }
                if (!IsCurrent(lease)) return;
            }

            string? artwork = null;
            try
            {
                artwork = await _host.ResolveArtworkAsync(e.Current, lease.Token);
            }
            catch (OperationCanceledException) when (IsCancellationOrShutdown(lease)) { return; }
            catch (Exception exception)
            {
                await ObserveTransitionStepFailureAsync("transition-artwork-failed", "Could not load track artwork", e.Current, exception, lease);
            }
            if (!IsCurrent(lease)) return;

            if (artwork is not null)
            {
                await _ui.InvokeAsync(() =>
                {
                    if (!IsCurrent(lease)) return;
                    _host.ApplyTransitionedArtwork(e.Current, artwork);
                }, lease.Token);
            }
            if (!IsCurrent(lease)) return;

            try
            {
                await _host.LoadBookmarksAsync(e.Current, lease.Token, () => IsCurrent(lease));
            }
            catch (OperationCanceledException) when (IsCancellationOrShutdown(lease)) { return; }
            catch (Exception exception)
            {
                await ObserveTransitionStepFailureAsync("transition-bookmarks-failed", "Could not load bookmarks", e.Current, exception, lease);
            }
            if (!IsCurrent(lease)) return;

            try
            {
                await _host.LoadLyricsAsync(e.Current, lease.Token, () => IsCurrent(lease));
            }
            catch (OperationCanceledException) when (IsCancellationOrShutdown(lease)) { return; }
            catch (Exception exception)
            {
                await ObserveTransitionStepFailureAsync("transition-lyrics-failed", "Could not load lyrics", e.Current, exception, lease);
            }
            if (!IsCurrent(lease)) return;

            await RefreshQueuedTransitionAsync(force: true, lease.Token);
        }
        catch (OperationCanceledException) when (IsCancellationOrShutdown(lease)) { }
        finally
        {
            ReleaseTransition(lease);
        }
    }

    private async Task ParkAtQueueCursorAsync()
    {
        // An already-buffered but discarded successor really became audible at the last
        // boundary. Stopping that decoder alone would replay the removed item on the next Play.
        var lease = BeginTransition();
        try
        {
            if (_queue.Current is { } selected)
                await _audio.LoadAsync(BindLoadedOccurrence(selected), lease.Token); // paused, no phantom play count
            if (!IsCurrent(lease)) return;
            await _audio.StopAsync(lease.Token);
            if (IsCurrent(lease))
                await RefreshQueuedTransitionAsync(force: true, lease.Token);
        }
        catch (OperationCanceledException) when (IsCancellationOrShutdown(lease)) { }
        catch (Exception exception)
        {
            if (!IsCurrent(lease)) return;
            await _audio.StopAsync(lease.Token);
            await ObserveTransitionStepFailureAsync("park-after-boundary-failed", "Could not restore stopped track",
                _queue.Current, exception, lease);
        }
        finally { ReleaseTransition(lease); }
    }

    private async Task HandlePlaybackEndedOnUiAsync(long expectedGeneration)
    {
        if (_shuttingDown || _disposed) return;

        if (expectedGeneration != CurrentGeneration)
        {
            _log.Write(
                ApplicationLogLevel.Information,
                "audio",
                "stale-playback-ended-ignored",
                new Dictionary<string, object?>
                {
                    ["expectedGeneration"] = expectedGeneration,
                    ["currentGeneration"] = CurrentGeneration
                });
            return;
        }

        var lease = BeginTransition();
        try
        {
            _sleepTimer.NotifyTrackEnded();
            if (_host.StopAfterCurrent || _host.StopAfterQueue && !_host.HasAutomaticQueueSuccessor())
            {
                var completedMode = _host.StopModeText;
                _host.ClearStopModes();
                try
                {
                    await _settings.UpdateAsync(settings =>
                    {
                        settings.StopAfterCurrent = false;
                        settings.StopAfterQueue = false;
                    }, lease.Token);
                }
                catch (OperationCanceledException) when (IsCancellationOrShutdown(lease)) { return; }
                catch (Exception exception)
                {
                    await ObserveTransitionStepFailureAsync("stop-mode-settings-failed", "Could not save stop mode", null, exception, lease);
                }
                if (!IsCurrent(lease)) return;

                await _audio.StopAsync(lease.Token);
                if (!IsCurrent(lease)) return;

                await _ui.InvokeAsync(() =>
                {
                    if (!IsCurrent(lease)) return;
                    _host.ShowNotice($"{completedMode} completed", ToastSeverity.Success);
                }, lease.Token);
                return;
            }

            var next = AdvanceAtBoundary();
            if (next is not null)
                await ChangeTrackWithLeaseAsync(next, lease, failedPaths: null);
        }
        catch (OperationCanceledException) when (IsCancellationOrShutdown(lease)) { }
        catch (Exception exception)
        {
            _log.Write(ApplicationLogLevel.Error, "audio", "playback-ended-failed", exception: exception);
            if (IsCurrent(lease))
            {
                var message = exception.GetBaseException().Message;
                await _ui.InvokeAsync(() =>
                {
                    if (!IsCurrent(lease)) return;
                    _host.SetStatusText($"Playback failed · {message}");
                    _host.ShowNotice($"Playback failed: {message}", ToastSeverity.Error);
                }, CancellationToken.None);
            }
        }
        finally
        {
            ReleaseTransition(lease);
        }
    }

    private async Task ChangeTrackWithLeaseAsync(
        Track track,
        TransitionLease lease,
        HashSet<string>? failedPaths,
        PlaybackState intent = PlaybackState.Playing)
    {
        if (!IsCurrent(lease)) return;
        UpdateManualTrackTarget(lease, track.Path, intent);

        try
        {
            string? artwork = null;
            try
            {
                artwork = await _host.ResolveArtworkAsync(track, lease.Token);
            }
            catch (OperationCanceledException) when (IsCancellationOrShutdown(lease)) { return; }
            catch (Exception exception)
            {
                await ObserveTransitionStepFailureAsync("track-artwork-failed", "Could not load track artwork", track, exception, lease);
            }
            if (!IsCurrent(lease)) return;

            if (artwork is not null) track = track with { ArtworkPath = artwork };

            AudioPlaybackOptions options = null!;
            await _ui.InvokeAsync(() =>
            {
                if (!IsCurrent(lease)) return;
                _host.ApplyTrackPlaybackSettings(track);
                options = _host.CurrentPlaybackOptions(track);
            }, lease.Token);
            if (!IsCurrent(lease)) return;

            await _audio.SetPlaybackOptionsAsync(options, lease.Token);
            if (!IsCurrent(lease)) return;

            track = BindLoadedOccurrence(track);
            await _audio.LoadAsync(track, lease.Token);
            if (!IsCurrent(lease)) return;

            if (intent != PlaybackState.Playing)
            {
                // Load may open an endpoint; let the normal pause/stop path park it again.
                if (intent == PlaybackState.Paused) await _audio.PauseAsync(lease.Token);
                else await _audio.StopAsync(lease.Token);
                if (!IsCurrent(lease)) return;
                _unheardPreparedTrack = track;
            }
            await RefreshQueuedTransitionAsync(force: true, lease.Token);
            if (!IsCurrent(lease)) return;

            // Read the last play/pause intent and issue the transport action on the UI dispatcher
            // as one turn. A delayed decode/preload must never restart a track after a user pause.
            await _ui.InvokeAsync(() =>
            {
                if (!IsCurrent(lease)) return Task.CompletedTask;
                var original = intent;
                lock (_transitionGate)
                {
                    intent = lease.State.PendingTransport ?? original;
                    lease.State.PendingTransport = null;
                }
                if (intent == PlaybackState.Playing)
                {
                    _unheardPreparedTrack = null;
                    return _audio.PlayAsync(lease.Token);
                }
                _unheardPreparedTrack = track;
                if (intent == original) return Task.CompletedTask; // already parked before preload
                return intent == PlaybackState.Paused ? _audio.PauseAsync(lease.Token) : _audio.StopAsync(lease.Token);
            }, lease.Token).Unwrap();
            if (!IsCurrent(lease)) return;

            await _ui.InvokeAsync(() =>
            {
                if (!IsCurrent(lease)) return;
                _host.ClearPlaybackFailure(track.Path);
                _queue.UpdateMatchingTracks(row => string.Equals(row.Path, track.Path, StringComparison.OrdinalIgnoreCase)
                    ? WithDisplayMetadata(track, row) : null, includeHistory: false);
                if (intent == PlaybackState.Playing) _host.RecordQueueHistory(track);
            }, lease.Token);
            if (!IsCurrent(lease)) return;

            if (intent == PlaybackState.Playing && track.Id > 0)
            {
                try
                {
                    await _repository.RecordPlayAsync(track.Id, lease.Token);
                }
                catch (OperationCanceledException) when (IsCancellationOrShutdown(lease)) { return; }
                catch (Exception exception)
                {
                    await ObserveTransitionStepFailureAsync("record-play-failed", "Could not record play count", track, exception, lease);
                }
                if (!IsCurrent(lease)) return;
            }

            try
            {
                await _host.LoadBookmarksAsync(track, lease.Token, () => IsCurrent(lease));
            }
            catch (OperationCanceledException) when (IsCancellationOrShutdown(lease)) { return; }
            catch (Exception exception)
            {
                await ObserveTransitionStepFailureAsync("load-bookmarks-failed", "Could not load bookmarks", track, exception, lease);
            }
            if (!IsCurrent(lease)) return;

            try
            {
                await _host.LoadLyricsAsync(track, lease.Token, () => IsCurrent(lease));
            }
            catch (OperationCanceledException) when (IsCancellationOrShutdown(lease)) { return; }
            catch (Exception exception)
            {
                await ObserveTransitionStepFailureAsync("load-lyrics-failed", "Could not load lyrics", track, exception, lease);
            }
        }
        catch (OperationCanceledException) when (IsCancellationOrShutdown(lease)) { }
        catch (Exception exception) when (TrackFailurePolicy.IsRecoverable(exception))
        {
            if (!IsCurrent(lease)) return;

            failedPaths ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            failedPaths.Add(track.Path);
            var friendly = TrackFailurePolicy.FriendlyMessage(exception);
            Track? next = null;
            await _ui.InvokeAsync(() =>
            {
                if (!IsCurrent(lease)) return;
                _host.RecordPlaybackFailure(track.Path, friendly);
                _host.ShowNotice($"Could not play {track.Title}: {friendly}", ToastSeverity.Error);
                _host.RefreshQueueView();
                _host.SetStatusText($"Skipped {track.Title} · {friendly}");
                lock (_transitionGate)
                    intent = lease.State.PendingTransport ?? intent;
                if (intent == PlaybackState.Playing)
                    next = AdvancePastFailedPaths(failedPaths);
            }, lease.Token);
            _log.Write(
                ApplicationLogLevel.Warning,
                "audio",
                "track-skipped",
                new Dictionary<string, object?>
                {
                    ["path"] = track.Path,
                    ["attempted"] = failedPaths.Count
                },
                exception);

            if (!IsCurrent(lease)) return;
            if (next is not null)
            {
                // Synchronous decoder errors in a long queue must not recurse on the UI stack.
                await Task.Yield();
                if (IsCurrent(lease)) await ChangeTrackWithLeaseAsync(next, lease, failedPaths);
            }
            else
                await _audio.StopAsync(lease.Token);
        }
        catch (Exception exception)
        {
            if (!IsCurrent(lease)) return;

            var baseMessage = exception.GetBaseException().Message;
            await _ui.InvokeAsync(() =>
            {
                if (!IsCurrent(lease)) return;
                _host.RecordPlaybackFailure(track.Path, baseMessage);
                _host.ShowNotice($"Playback failed: {baseMessage}", ToastSeverity.Error);
                _host.RefreshQueueView();
                _host.SetStatusText(exception.Message);
            }, CancellationToken.None);
            _log.Write(
                ApplicationLogLevel.Error,
                "audio",
                "track-load-failed",
                new Dictionary<string, object?> { ["path"] = track.Path },
                exception);
        }
    }

    private Track? AdvancePastFailedPaths(HashSet<string> failedPaths)
    {
        if (!_queue.Items.Any(entry => !failedPaths.Contains(entry.Track.Path))) return null;
        // Finish this deck; only Repeat All permits one more full cycle. Duplicate rows
        // for a failed file consume their queue position, but are never reopened.
        var hops = (long)_queue.UpcomingCount + (_queue.RepeatMode == RepeatMode.All ? _queue.Items.Count : 0);
        while (hops-- > 0 && _queue.Advance(manual: true) is { } candidate)
            if (!failedPaths.Contains(candidate.Path)) return candidate;
        return null;
    }

    private void ApplyStateSnapshotOnUi(PlaybackSnapshot snapshot, bool forceTimelineSync)
    {
        var diagnostics = snapshot.Diagnostics ?? _audio.Diagnostics;
        _host.LatestDiagnostics = diagnostics;

        var presentedTrack = ResolvePresentedTrack(snapshot);
        var trackChanged = !Equals(_host.CurrentTrack, presentedTrack);

        _shownRawTrack = snapshot.Track;
        _host.SetPresentedTrack(
            presentedTrack,
            notifyNowPlayingView: trackChanged && _host.CurrentView == "Now Playing");

        var durationChanged = _lastPresentedDuration != snapshot.Duration;
        if (durationChanged)
            _lastPresentedDuration = snapshot.Duration;

        _host.SetPlaybackPresentation(
            snapshot.State,
            durationChanged,
            snapshot.Duration,
            updatePosition: !_host.IsUserSeeking,
            snapshot.Position,
            snapshot.Error);

        SyncDiagnosticsOnUi(diagnostics);

        var hasPrevious = _host.HasPreviousTrack();
        var hasNext = _host.HasNextTrack();
        var mediaSnapshot = ReferenceEquals(presentedTrack, snapshot.Track)
            ? snapshot
            : snapshot with { Track = presentedTrack };
        _host.SyncListeningPresence(mediaSnapshot);
        SyncSystemMediaOnUi(mediaSnapshot, hasPrevious, hasNext, forceTimelineSync);
    }

    private Track? ResolvePresentedTrack(PlaybackSnapshot snapshot)
    {
        var rawTrack = snapshot.Track;
        var sourceFormat = snapshot.Diagnostics?.SourceFormat;
        // The decoder owns identity and timing, but its track was captured when the
        // stream opened. Read saved labels/feedback only from the matching occurrence.
        var metadata = rawTrack;
        if (rawTrack is not null)
        {
            var entry = _queue.CurrentEntry;
            if (entry is not null && IsAudibleOccurrence(entry, rawTrack)
                && string.Equals(entry.Track.Path, rawTrack.Path, StringComparison.OrdinalIgnoreCase))
                metadata = entry.Track;
            else if (ReferenceEquals(_shownRawTrack, rawTrack) && _host.CurrentTrack is { } showing
                && string.Equals(showing.Path, rawTrack.Path, StringComparison.OrdinalIgnoreCase))
                metadata = showing;
        }
        string? cachedArtwork = null;
        if (rawTrack is not null && _host.TryGetResolvedArtwork(rawTrack.Path, out var artwork))
            cachedArtwork = artwork;

        if (ReferenceEquals(_lastRawTrack, rawTrack)
            && Equals(_lastSourceFormat, sourceFormat)
            && ReferenceEquals(_lastMetadataSource, metadata)
            && string.Equals(_lastResolvedArtwork, cachedArtwork, StringComparison.OrdinalIgnoreCase))
        {
            return _resolvedTrack;
        }

        var track = rawTrack is not null && metadata is not null ? WithDisplayMetadata(rawTrack, metadata) : rawTrack;
        if (track is not null && sourceFormat is not null)
        {
            var enrichedRate = track.SampleRate > 0 ? track.SampleRate : sourceFormat.SampleRate;
            var enrichedBits = track.BitsPerSample > 0 ? track.BitsPerSample : sourceFormat.BitsPerSample;
            var enrichedChannels = track.Channels > 0 ? track.Channels : sourceFormat.Channels;
            if (enrichedRate != track.SampleRate
                || enrichedBits != track.BitsPerSample
                || enrichedChannels != track.Channels)
            {
                track = track with
                {
                    SampleRate = enrichedRate,
                    BitsPerSample = enrichedBits,
                    Channels = enrichedChannels
                };
            }
        }

        if (track is not null
            && cachedArtwork is not null
            && !string.Equals(track.ArtworkPath, cachedArtwork, StringComparison.OrdinalIgnoreCase))
        {
            track = track with { ArtworkPath = cachedArtwork };
        }

        _lastRawTrack = rawTrack;
        _lastMetadataSource = metadata;
        _lastSourceFormat = sourceFormat;
        _lastResolvedArtwork = cachedArtwork;
        _resolvedTrack = track;
        return track;
    }

    // Editable descriptive tags are not decoder identity, segment boundaries, or
    // resolved artwork. A freshly read tag record need not even carry a database ID.
    private static Track WithDisplayMetadata(Track target, Track tags, bool includeFeedback = true) =>
        Equals(target, tags) ? target : target with
        {
            Title = tags.Title, Artist = tags.Artist, AlbumArtist = tags.AlbumArtist, Album = tags.Album,
            ArtistSort = tags.ArtistSort, AlbumArtistSort = tags.AlbumArtistSort, AlbumSort = tags.AlbumSort,
            Genre = tags.Genre, Year = tags.Year, TrackNumber = tags.TrackNumber, DiscNumber = tags.DiscNumber,
            Comment = tags.Comment, Grouping = tags.Grouping, Composer = tags.Composer,
            Conductor = tags.Conductor, ReleaseType = tags.ReleaseType, IsCompilation = tags.IsCompilation,
            Rating = includeFeedback ? tags.Rating : target.Rating,
            IsLoved = includeFeedback ? tags.IsLoved : target.IsLoved
        };

    public void ApplySavedTagEdits(IReadOnlyList<MetadataEditResult> results, bool undo)
    {
        var byPath = new Dictionary<string, Track>(StringComparer.OrdinalIgnoreCase);
        foreach (var edit in undo ? results.Reverse() : results)
            byPath[edit.Before.Path] = undo ? edit.Before : edit.After;

        // One content notification for the batch; no queue selection or audio reload.
        _queue.UpdateMatchingTracks(row => byPath.TryGetValue(row.Path, out var tags)
            ? WithDisplayMetadata(row, tags, includeFeedback: false) : null);
        if (_audio.Snapshot is { Track: { } audible } snapshot && byPath.TryGetValue(audible.Path, out var saved))
        {
            if (_host.CurrentTrack is { } shown && string.Equals(shown.Path, audible.Path, StringComparison.OrdinalIgnoreCase))
                _host.SetPresentedTrack(WithDisplayMetadata(shown, saved, includeFeedback: false), _host.CurrentView == "Now Playing");
            HandleStateChanged(snapshot);
        }
    }

    private void SyncDiagnosticsOnUi(AudioDiagnostics? diagnostics)
    {
        var previous = _lastDiagnosticsKey;
        var old = previous?.Probe;
        // Compare the source fields before doing string interpolation. The timing label
        // can round two distinct callback times to the same text.
        var sameMode = previous is not null && old?.EffectiveMode == diagnostics?.EffectiveMode
            && old?.PipelineMode == diagnostics?.PipelineMode;
        var sameEndpoint = previous is not null && old?.FallbackActive == diagnostics?.FallbackActive
            && old?.RequestedDevice == diagnostics?.RequestedDevice && old?.EffectiveDevice == diagnostics?.EffectiveDevice;
        var sameTiming = previous is not null && old?.LastCallbackMilliseconds == diagnostics?.LastCallbackMilliseconds
            && old?.MaximumCallbackMilliseconds == diagnostics?.MaximumCallbackMilliseconds
            && old?.Underruns == diagnostics?.Underruns && old?.RecoveryAttempts == diagnostics?.RecoveryAttempts
            && old?.ProcessingLatencyMilliseconds == diagnostics?.ProcessingLatencyMilliseconds
            && old?.Processor == diagnostics?.Processor && old?.TimelineClock == diagnostics?.TimelineClock;
        var current = new DiagnosticPresentationKey(
            diagnostics is not null,
            _host.GetDiagnosticHeadline(diagnostics),
            sameMode ? previous!.Value.Mode : _host.GetDiagnosticMode(diagnostics),
            previous is { } p && Equals(old?.SourceFormat, diagnostics?.SourceFormat) ? p.Source : _host.GetDiagnosticSource(diagnostics),
            previous is { } q && Equals(old?.OutputFormat, diagnostics?.OutputFormat) ? q.Output : _host.GetDiagnosticOutput(diagnostics),
            _host.GetDiagnosticDecoder(diagnostics),
            _host.DiagnosticBufferMilliseconds,
            sameEndpoint ? previous!.Value.Endpoint : _host.GetDiagnosticEndpoint(diagnostics),
            sameTiming ? previous!.Value.Timing : _host.GetDiagnosticTiming(diagnostics),
            _host.GetDiagnosticReason(diagnostics),
            diagnostics);

        _lastDiagnosticsKey = current;
        if (previous is not { } last)
        {
            _host.RaiseDiagnosticProperties(AllDiagnosticPropertyNames);
            return;
        }

        // Most ticks change only the live measurements and timing.
        if (last.HasDiagnostics == current.HasDiagnostics && last.Headline == current.Headline &&
            last.Mode == current.Mode && last.Source == current.Source && last.Output == current.Output &&
            last.Decoder == current.Decoder && last.Buffer == current.Buffer && last.Endpoint == current.Endpoint &&
            last.Reason == current.Reason)
        {
            if (last.Timing != current.Timing) _host.RaiseDiagnosticProperties(TimingAndProbe);
            else if (!Equals(last.Probe, current.Probe)) _host.RaiseDiagnosticProperties(ProbeOnly);
            return;
        }

        var changed = new List<string>(11);
        if (!Equals(last.Probe, current.Probe)) changed.Add("OutputProbe");
        if (last.HasDiagnostics != current.HasDiagnostics) changed.Add("HasAudioDiagnostics");
        if (last.Headline != current.Headline) changed.Add("DiagnosticHeadline");
        if (last.Mode != current.Mode) changed.Add("DiagnosticMode");
        if (last.Source != current.Source) changed.Add("DiagnosticSource");
        if (last.Output != current.Output) changed.Add("DiagnosticOutput");
        if (last.Decoder != current.Decoder) changed.Add("DiagnosticDecoder");
        if (last.Buffer != current.Buffer) changed.Add("DiagnosticBuffer");
        if (last.Endpoint != current.Endpoint) changed.Add("DiagnosticEndpoint");
        if (last.Timing != current.Timing) changed.Add("DiagnosticTiming");
        if (last.Reason != current.Reason) changed.Add("DiagnosticReason");
        _host.RaiseDiagnosticProperties(changed);
    }

    private void SyncSystemMediaOnUi(
        PlaybackSnapshot snapshot,
        bool hasPrevious,
        bool hasNext,
        bool forceTimelineSync)
    {
        var track = snapshot.Track;
        var key = new MediaPresentationKey(
            track?.Path,
            track?.Title,
            track?.DisplayArtist,
            track?.DisplayAlbum,
            snapshot.State,
            snapshot.Duration,
            hasPrevious,
            hasNext);

        var now = _utcNow();
        var stateOrMetadataChanged = !_hasMediaTimelineUpdate || !Equals(_lastMediaKey, key);
        var duration = snapshot.Duration < TimeSpan.Zero ? TimeSpan.Zero : snapshot.Duration;
        var position = snapshot.Position < TimeSpan.Zero
            ? TimeSpan.Zero
            : snapshot.Position > duration
                ? duration
                : snapshot.Position;
        var positionChanged = position != _lastMediaPosition;

        var shouldUpdateTimeline = false;
        if (forceTimelineSync || stateOrMetadataChanged)
        {
            shouldUpdateTimeline = true;
        }
        else if (positionChanged)
        {
            var elapsed = now - _lastMediaUpdateUtc;
            var speed = snapshot.Speed > 0 ? snapshot.Speed : 1.0;
            var expected = _lastMediaPosition + TimeSpan.FromTicks((long)(elapsed.Ticks * speed));
            var isJump = snapshot.State != PlaybackState.Playing
                         || position == TimeSpan.Zero
                         || position < _lastMediaPosition
                         || (position - expected).Duration() > MediaSeekJumpTolerance;
            shouldUpdateTimeline = isJump || elapsed >= MediaTimelineInterval;
        }

        if (!stateOrMetadataChanged && !shouldUpdateTimeline)
            return;

        _systemMedia.Update(snapshot, hasPrevious, hasNext);
        _lastMediaKey = key;
        if (shouldUpdateTimeline)
        {
            _lastMediaPosition = position;
            _lastMediaUpdateUtc = now;
            _hasMediaTimelineUpdate = true;
        }
    }

    private void LogPlaybackStateChangeIfNeeded(PlaybackSnapshot snapshot)
    {
        var trackPath = snapshot.Track?.Path;
        lock (_logGate)
        {
            if (_lastLoggedPlaybackState == snapshot.State
                && string.Equals(_lastLoggedTrackPath, trackPath, StringComparison.OrdinalIgnoreCase)
                && string.Equals(_lastLoggedAudioError, snapshot.Error, StringComparison.Ordinal))
            {
                return;
            }

            _lastLoggedPlaybackState = snapshot.State;
            _lastLoggedTrackPath = trackPath;
            _lastLoggedAudioError = snapshot.Error;
        }

        _log.Write(
            string.IsNullOrWhiteSpace(snapshot.Error)
                ? ApplicationLogLevel.Information
                : ApplicationLogLevel.Error,
            "audio",
            "state-changed",
            new Dictionary<string, object?>
            {
                ["state"] = snapshot.State.ToString(),
                ["track"] = trackPath,
                ["error"] = snapshot.Error
            });
    }

    private TransitionLease BeginTransition(string? manualTrackPath = null)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeToken);
        var state = new TransitionCtsState(cts);
        TransitionCtsState? previous;
        long generation;

        lock (_transitionGate)
        {
            generation = Interlocked.Increment(ref _generation);
            previous = _activeTransition;
            _activeTransition = state;
            _activeManualTrackPath = manualTrackPath;
        }

        previous?.CancelAndRelease();
        return new TransitionLease(generation, state);
    }

    private void UpdateManualTrackTarget(TransitionLease lease, string path, PlaybackState intent)
    {
        lock (_transitionGate)
        {
            if (Volatile.Read(ref _generation) == lease.Generation)
            {
                _activeManualTrackPath = path;
                lease.State.PendingTransport ??= intent;
            }
        }
    }

    private void ReleaseTransition(TransitionLease lease)
    {
        bool ownedBySlot;
        lock (_transitionGate)
        {
            ownedBySlot = ReferenceEquals(_activeTransition, lease.State);
            if (ownedBySlot)
            {
                _activeTransition = null;
                _activeManualTrackPath = null;
            }
        }

        if (ownedBySlot)
            lease.State.Release();
        lease.State.Release();
    }

    private bool IsCurrent(TransitionLease lease) =>
        !_shuttingDown
        && !_disposed
        && !lease.Token.IsCancellationRequested
        && lease.Generation == Volatile.Read(ref _generation);

    private bool IsCancellationOrShutdown(TransitionLease lease) =>
        _shuttingDown || _disposed || lease.Token.IsCancellationRequested || _lifetimeToken.IsCancellationRequested;

    private async Task ObserveTransitionStepFailureAsync(
        string operation,
        string userSummary,
        Track? track,
        Exception exception,
        TransitionLease lease)
    {
        _log.Write(
            ApplicationLogLevel.Warning,
            "audio",
            operation,
            track is null ? null : new Dictionary<string, object?> { ["path"] = track.Path },
            exception);

        if (!IsCurrent(lease)) return;

        var message = $"{userSummary} · {exception.GetBaseException().Message}";
        await _ui.InvokeAsync(() =>
        {
            if (!IsCurrent(lease)) return;
            _host.SetStatusText(message);
        }, CancellationToken.None);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _shuttingDown = true;
        InvalidateActiveTransition();
    }

    private static readonly string[] AllDiagnosticPropertyNames =
    [
        "OutputProbe",
        "HasAudioDiagnostics",
        "DiagnosticHeadline",
        "DiagnosticMode",
        "DiagnosticSource",
        "DiagnosticOutput",
        "DiagnosticDecoder",
        "DiagnosticBuffer",
        "DiagnosticEndpoint",
        "DiagnosticTiming",
        "DiagnosticReason"
    ];

    private static readonly string[] ProbeOnly = ["OutputProbe"];
    private static readonly string[] TimingAndProbe = ["OutputProbe", "DiagnosticTiming"];

    private readonly record struct DiagnosticPresentationKey(
        bool HasDiagnostics,
        string Headline,
        string Mode,
        string Source,
        string Output,
        string Decoder,
        int Buffer,
        string Endpoint,
        string Timing,
        string Reason,
        AudioDiagnostics? Probe);

    private sealed record MediaPresentationKey(
        string? TrackPath,
        string? Title,
        string? Artist,
        string? Album,
        PlaybackState State,
        TimeSpan Duration,
        bool HasPrevious,
        bool HasNext);

    private readonly record struct TransitionLease(long Generation, TransitionCtsState State)
    {
        public CancellationToken Token => State.Token;
    }

    private sealed class TransitionCtsState
    {
        private readonly CancellationTokenSource _cts;
        // Two references initially: one owned by _activeTransition, one by the creating TransitionLease.
        private int _refCount = 2;

        public TransitionCtsState(CancellationTokenSource cts)
        {
            _cts = cts;
            Token = cts.Token;
        }

        public CancellationToken Token { get; }
        public PlaybackState? PendingTransport { get; set; } // accessed under _transitionGate

        public void CancelAndRelease()
        {
            try { _cts.Cancel(); }
            catch (ObjectDisposedException) { }
            Release();
        }

        public void Release()
        {
            if (Interlocked.Decrement(ref _refCount) == 0)
                _cts.Dispose();
        }
    }
}
