using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Windows.Threading;
using Dextromethorphan.App.Diagnostics;
using Dextromethorphan.App.Lyrics;
using Dextromethorphan.App.UI;
using Dextromethorphan.App.ViewModels;
using Dextromethorphan.Core.Abstractions;
using Dextromethorphan.Core.Library;
using Dextromethorphan.Core.Models;
using Dextromethorphan.Core.Playback;
using Dextromethorphan.Infrastructure.Audio;
using Dextromethorphan.Infrastructure.Library;
using Dextromethorphan.Infrastructure.Storage;

namespace Dextromethorphan.Tests;

[Collection(WpfTestCollection.Name)]
public sealed partial class PlaybackLifecycleAndCoordinatorTests
{
    [Fact]
    public async Task PlaylistHistoryRestoresOrderAcrossMovesAndAppends()
    {
        var token = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("dxm-playlist-");
        var library = new SqliteLibraryRepository(new AppPaths(root.FullName));
        var playlists = new SqlitePlaylistRepository(library);
        try
        {
            await library.InitializeAsync(token);
            await library.UpsertBatchAsync(Enumerable.Range(1, 4).Select(i =>
                CreateTrack(i, Path.Combine(root.FullName, $"{i}.flac"), $"{i}", "Artist", "Album", 60)).ToArray(), token);
            var tracks = (await library.GetAllAsync(token)).OrderBy(t => t.Title).ToArray();
            var id = await playlists.CreateManualAsync("History", token);
            var playlist = (await playlists.GetAsync(id, token))!;
            var original = tracks.Take(3).Select(t => t.Id).ToArray();
            await playlists.AddTracksAsync(id, original, token);
            await using var harness = new MainViewModelHarness(libraryOverride: library, playlistOverride: playlists);
            var vm = harness.ViewModel;
            await vm.InitializeAsync();
            var card = vm.Playlists.Single(p => p.PlaylistId == id);
            await vm.MoveTracksInPlaylistAsync(card, [tracks[2].Path, tracks[0].Path], 1);
            long[] moved = [original[1], original[0], original[2]];
            Assert.Equal(moved, await playlists.GetTrackIdsAsync(playlist, token));
            await vm.AddPathsToPlaylistAsync(card, [tracks[3].Path, tracks[0].Path]);
            long[] appended = [.. moved, tracks[3].Id];
            Assert.Equal(appended, await playlists.GetTrackIdsAsync(playlist, token));
            await vm.UndoPlaylistAsync();
            Assert.Equal(moved, await playlists.GetTrackIdsAsync(playlist, token));
            await vm.UndoPlaylistAsync();
            Assert.Equal(original, await playlists.GetTrackIdsAsync(playlist, token));
            await vm.RedoPlaylistAsync();
            Assert.Equal(moved, await playlists.GetTrackIdsAsync(playlist, token));
            await vm.RedoPlaylistAsync();
            Assert.Equal(appended, await playlists.GetTrackIdsAsync(playlist, token));

            // Redo creates a new playlist ID. Subsequent undo must use that ID
            // and the initial order must survive changes to the caller's selection.
            var selection = new[] { tracks[2], tracks[0] };
            await vm.SavePlaylistAsync(null, new("From selection", "", null, PlaylistKind.Manual, null), selection);
            selection[0] = tracks[1];
            await vm.UndoPlaylistAsync();
            await vm.RedoPlaylistAsync();
            var recreated = (await playlists.GetAllAsync(token)).Single(p => p.Name == "From selection");
            Assert.Equal([tracks[2].Id, tracks[0].Id], await playlists.GetTrackIdsAsync(recreated, token));
            await vm.UndoPlaylistAsync();
            Assert.Null(await playlists.GetAsync(recreated.Id, token));
        }
        finally
        {
            using var connection = new Microsoft.Data.Sqlite.SqliteConnection(library.ConnectionString);
            Microsoft.Data.Sqlite.SqliteConnection.ClearPool(connection);
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task WatcherBatchArrivingDuringReadDoesNotDiscardEarlierChanges()
    {
        await using var harness = new MainViewModelHarness();
        var first = CreateTrack(1, "C:\\music\\first.flac", "First", "A", "First album", 60);
        var second = CreateTrack(2, "C:\\music\\second.flac", "Second", "B", "Second album", 60);
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Repository.OnGetByPaths = async (paths, token) =>
        {
            if (paths.Contains(first.Path))
            {
                started.TrySetResult(token);
                await release.Task.WaitAsync(token);
                return new Dictionary<string, Track> { [first.Path] = first };
            }
            return new Dictionary<string, Track> { [second.Path] = second };
        };
        harness.Scanner.RaiseFilesChanged(new LibraryFileChange(LibraryFileChangeKind.AddedOrUpdated, first.Path));
        var firstToken = await started.Task.WaitAsync(TimeSpan.FromSeconds(4), TestContext.Current.CancellationToken);
        harness.Scanner.RaiseFilesChanged(new LibraryFileChange(LibraryFileChangeKind.AddedOrUpdated, second.Path));
        Assert.False(firstToken.IsCancellationRequested);
        release.SetResult();
        await harness.WaitUntilAsync(() => harness.ViewModel.Albums.Count == 2);
        Assert.Contains(harness.ViewModel.Albums, album => album.Title == "First album");
        Assert.Contains(harness.ViewModel.Albums, album => album.Title == "Second album");
    }

    [Fact]
    public async Task DiagnosticBindingsReusePresentedSnapshotAndRefreshWhenOpened()
    {
        await using var harness = new MainViewModelHarness();
        var diagnostics = new AudioDiagnostics(
            AudioPipelineMode.Direct, WasapiMode.Shared, WasapiMode.Shared,
            new AudioFormatInfo(44_100, 16, 2, "Pcm"),
            new AudioFormatInfo(44_100, 16, 2, "Pcm"),
            false, true, "WAV", "Original pipeline");
        harness.Audio.Diagnostics = diagnostics;
        harness.Audio.RaiseStateChanged(harness.Audio.Snapshot with { Diagnostics = diagnostics });
        var reads = harness.Audio.DiagnosticsReadCount;
        for (var index = 0; index < 20; index++)
        {
            Assert.Same(diagnostics, harness.ViewModel.OutputProbe);
            Assert.True(harness.ViewModel.HasAudioDiagnostics);
            Assert.Contains("Shared", harness.ViewModel.DiagnosticMode);
            Assert.Contains("44.1", harness.ViewModel.DiagnosticSource);
            Assert.Contains("44.1", harness.ViewModel.DiagnosticOutput);
            Assert.Equal("WAV", harness.ViewModel.DiagnosticDecoder);
            Assert.Equal("Original pipeline", harness.ViewModel.DiagnosticReason);
            Assert.Contains("underruns", harness.ViewModel.DiagnosticTiming);
        }
        Assert.Equal(reads, harness.Audio.DiagnosticsReadCount);

        harness.Audio.Diagnostics = diagnostics with { Reason = "Device changed" };
        harness.ViewModel.DiagnosticsVisible = true;
        Assert.Equal("Device changed", harness.ViewModel.DiagnosticReason);
        harness.ViewModel.DiagnosticsVisible = false;
        harness.Audio.Diagnostics = null;
        harness.ViewModel.DiagnosticsVisible = true;
        Assert.False(harness.ViewModel.HasAudioDiagnostics);
        Assert.Null(harness.ViewModel.OutputProbe);
    }

    [Fact]
    public async Task AudioOnStateChanged_SeparatesFastPositionFromUnchangedMetadataDiagnosticsAndMedia()
    {
        await using var harness = new MainViewModelHarness();
        var track = CreateTrack(1, "C:\\music\\alpha.flac", "Alpha", "Artist", "Album", 180, lyrics: "[00:01.00]First line\n[00:01.40]Second line");
        harness.Queue.Replace([track, CreateTrack(2, "C:\\music\\beta.flac", "Beta", "Artist", "Album", 180)]);
        await harness.InvokeLoadLyricsAsync(track);

        var diagnostics = new AudioDiagnostics(
            AudioPipelineMode.Direct,
            WasapiMode.Exclusive,
            WasapiMode.Exclusive,
            new AudioFormatInfo(44_100, 16, 2, "Pcm"),
            new AudioFormatInfo(44_100, 16, 2, "Pcm"),
            IsBitPerfect: true,
            IsEventDriven: true,
            Decoder: "FLAC",
            Reason: "Direct decoded PCM",
            RequestedDevice: "DAC",
            EffectiveDevice: "DAC",
            LastCallbackMilliseconds: 1.1,
            MaximumCallbackMilliseconds: 1.5,
            Underruns: 0,
            RecoveryAttempts: 0);

        harness.Audio.Diagnostics = diagnostics;
        harness.SystemMedia.ResetCounts();
        harness.UtcNow = harness.UtcNow.AddMilliseconds(500);
        var initial = new PlaybackSnapshot(track, PlaybackState.Playing, TimeSpan.FromSeconds(1.2), TimeSpan.FromSeconds(180), 0.8, Diagnostics: diagnostics);
        harness.Audio.RaiseStateChanged(initial);

        Assert.Equal("Alpha", harness.ViewModel.CurrentTrack?.Title);
        Assert.Equal("First line", harness.ViewModel.ActiveLyric);
        Assert.Equal(1, harness.SystemMedia.UpdateCalls);

        var changedProperties = new List<string>();
        harness.ViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not null) changedProperties.Add(e.PropertyName);
        };
        harness.SystemMedia.ResetCounts();

        // Advance time by 100ms (within 500ms SMTC window) with identical metadata, state, and diagnostics.
        harness.UtcNow = harness.UtcNow.AddMilliseconds(100);
        harness.Audio.RaiseStateChanged(initial with { Position = TimeSpan.FromSeconds(1.3) });
        harness.UtcNow = harness.UtcNow.AddMilliseconds(100);
        harness.Audio.RaiseStateChanged(initial with { Position = TimeSpan.FromSeconds(1.45) });

        Assert.Equal(1.45, harness.ViewModel.PositionSeconds, 2);
        Assert.Equal("Second line", harness.ViewModel.ActiveLyric);
        Assert.Equal(0, harness.SystemMedia.UpdateCalls);

        Assert.DoesNotContain(nameof(MainViewModel.CurrentTrack), changedProperties);
        Assert.DoesNotContain(nameof(MainViewModel.DiagnosticHeadline), changedProperties);
        Assert.DoesNotContain(nameof(MainViewModel.DiagnosticMode), changedProperties);
        Assert.DoesNotContain(nameof(MainViewModel.DiagnosticSource), changedProperties);
        Assert.DoesNotContain(nameof(MainViewModel.DiagnosticOutput), changedProperties);
        Assert.DoesNotContain(nameof(MainViewModel.DiagnosticDecoder), changedProperties);
        Assert.DoesNotContain(nameof(MainViewModel.DiagnosticBuffer), changedProperties);
        Assert.DoesNotContain(nameof(MainViewModel.DiagnosticEndpoint), changedProperties);
        Assert.DoesNotContain(nameof(MainViewModel.DiagnosticReason), changedProperties);
        Assert.DoesNotContain(nameof(MainViewModel.DiagnosticTiming), changedProperties);
        Assert.DoesNotContain(nameof(MainViewModel.OutputProbe), changedProperties);

        // Once 500ms elapses, SMTC receives a timeline sync.
        harness.UtcNow = harness.UtcNow.AddMilliseconds(400);
        harness.Audio.RaiseStateChanged(initial with { Position = TimeSpan.FromSeconds(5.5) });
        Assert.Equal(1, harness.SystemMedia.UpdateCalls);
    }

    [Fact]
    public async Task AudioOnStateChanged_PreservesSeekPauseDeviceFallbackAndLiveTimingDiagnostics()
    {
        await using var harness = new MainViewModelHarness();
        var track = CreateTrack(1, "C:\\music\\alpha.flac", "Alpha", "Artist", "Album", 180);
        harness.Queue.Replace([track]);

        var baseDiag = new AudioDiagnostics(
            AudioPipelineMode.Direct,
            WasapiMode.Exclusive,
            WasapiMode.Exclusive,
            new AudioFormatInfo(96_000, 24, 2, "Pcm"),
            new AudioFormatInfo(96_000, 24, 2, "Pcm"),
            IsBitPerfect: true,
            IsEventDriven: true,
            Decoder: "FLAC",
            Reason: "Direct decoded PCM",
            RequestedDevice: "DAC",
            EffectiveDevice: "DAC",
            LastCallbackMilliseconds: 1.0,
            MaximumCallbackMilliseconds: 1.2);
        harness.Audio.Diagnostics = baseDiag;
        harness.Audio.RaiseStateChanged(new PlaybackSnapshot(track, PlaybackState.Playing, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(180), 0.8, Diagnostics: baseDiag));

        // 1) User seeking blocks timer overwrites until CommitSeekAsync completes, then forces SMTC timeline update.
        harness.ViewModel.BeginSeek();
        harness.ViewModel.PreviewSeek(40);
        harness.Audio.RaiseStateChanged(new PlaybackSnapshot(track, PlaybackState.Playing, TimeSpan.FromSeconds(10.2), TimeSpan.FromSeconds(180), 0.8, Diagnostics: baseDiag));
        Assert.Equal(40, harness.ViewModel.PositionSeconds, 2);

        harness.SystemMedia.ResetCounts();
        harness.UtcNow = harness.UtcNow.AddMilliseconds(50);
        await harness.ViewModel.CommitSeekAsync(75);
        Assert.Equal(75, harness.ViewModel.PositionSeconds, 2);
        Assert.True(harness.SystemMedia.UpdateCalls >= 1);
        Assert.Equal(TimeSpan.FromSeconds(75), harness.SystemMedia.LastSnapshot?.Position);

        // 2) Pause immediately updates PlayGlyph and SMTC.
        harness.SystemMedia.ResetCounts();
        harness.Audio.RaiseStateChanged(new PlaybackSnapshot(track, PlaybackState.Paused, TimeSpan.FromSeconds(75), TimeSpan.FromSeconds(180), 0.8, Diagnostics: baseDiag));
        Assert.Equal("▶", harness.ViewModel.PlayGlyph);
        Assert.Equal(1, harness.SystemMedia.UpdateCalls);
        Assert.Equal(PlaybackState.Paused, harness.SystemMedia.LastSnapshot?.State);

        // 3) Live timing diagnostics updates DiagnosticTiming + OutputProbe without re-raising unchanged static fields.
        var raised = new List<string>();
        harness.ViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not null) raised.Add(e.PropertyName);
        };

        var liveDiag = baseDiag with
        {
            LastCallbackMilliseconds = 2.4,
            MaximumCallbackMilliseconds = 3.1,
            Underruns = 1,
            OutputMeasurement = new AudioOutputMeasurement(4800, 0.25, 0.5, 0, true)
        };
        harness.Audio.Diagnostics = liveDiag;
        harness.Audio.RaiseStateChanged(new PlaybackSnapshot(track, PlaybackState.Playing, TimeSpan.FromSeconds(75.5), TimeSpan.FromSeconds(180), 0.8, Diagnostics: liveDiag));

        Assert.Contains(nameof(MainViewModel.DiagnosticTiming), raised);
        Assert.Contains(nameof(MainViewModel.OutputProbe), raised);
        Assert.DoesNotContain(nameof(MainViewModel.DiagnosticSource), raised);
        Assert.DoesNotContain(nameof(MainViewModel.DiagnosticDecoder), raised);
        Assert.Contains("1 underruns", harness.ViewModel.DiagnosticTiming);

        // 4) Device fallback updates Endpoint, Mode, Headline, Reason, and RecoveryAttempts.
        raised.Clear();
        var fallbackDiag = liveDiag with
        {
            PipelineMode = AudioPipelineMode.Dsp,
            EffectiveMode = WasapiMode.Shared,
            IsBitPerfect = false,
            EffectiveDevice = "Speakers (Realtek)",
            FallbackActive = true,
            FallbackReason = "Endpoint disconnected",
            RecoveryAttempts = 2,
            Reason = "Fell back to shared mode"
        };
        harness.Audio.Diagnostics = fallbackDiag;
        harness.Audio.RaiseStateChanged(new PlaybackSnapshot(track, PlaybackState.Playing, TimeSpan.FromSeconds(75.5), TimeSpan.FromSeconds(180), 0.8, Diagnostics: fallbackDiag));

        Assert.Contains(nameof(MainViewModel.DiagnosticEndpoint), raised);
        Assert.Contains(nameof(MainViewModel.DiagnosticMode), raised);
        Assert.Contains(nameof(MainViewModel.DiagnosticHeadline), raised);
        Assert.Contains(nameof(MainViewModel.DiagnosticReason), raised);
        Assert.Contains(nameof(MainViewModel.DiagnosticTiming), raised);
        Assert.Contains("DAC → Speakers (Realtek)", harness.ViewModel.DiagnosticEndpoint);
    }

    [Fact]
    public async Task RapidTrackTransitions_CancelStaleWorkAndPreventStaleResults()
    {
        await using var harness = new MainViewModelHarness();
        var track1 = CreateTrack(1, "C:\\music\\t1.flac", "Track 1", "A", "Alb", 120);
        var track2 = CreateTrack(2, "C:\\music\\t2.flac", "Track 2", "A", "Alb", 120);
        var track3 = CreateTrack(3, "C:\\music\\t3.flac", "Track 3", "A", "Alb", 120);
        var track4 = CreateTrack(4, "C:\\music\\t4.flac", "Track 4", "A", "Alb", 120);
        harness.Queue.Replace([track1, track2, track3, track4]);

        harness.Repository.SetBookmarks(track2.Id, [new PlaybackBookmark(20, track2.Id, "Stale T2", TimeSpan.FromSeconds(10), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)]);
        harness.Repository.SetBookmarks(track3.Id, [new PlaybackBookmark(30, track3.Id, "Fresh T3", TimeSpan.FromSeconds(20), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)]);
        harness.Artwork.SetArtwork(track2.Path, "C:\\art\\stale-t2.png");
        harness.Artwork.SetArtwork(track3.Path, "C:\\art\\fresh-t3.png");

        var t2OptionsGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken t2Token = default;
        harness.Audio.OnSetPlaybackOptions = (_, ct) =>
        {
            if (harness.Queue.Current?.Path == track2.Path && t2Token == default)
            {
                t2Token = ct;
                return t2OptionsGate.Task.WaitAsync(ct);
            }
            return Task.CompletedTask;
        };

        // Transition 1 -> 2 pauses on SetPlaybackOptionsAsync.
        harness.Audio.RaiseTrackTransitioned(new TrackTransitionedEventArgs(track1, track2, false));
        await harness.WaitUntilAsync(() => t2Token != default);

        // Immediately transition 2 -> 3 while 2 is still awaiting.
        harness.Audio.RaiseStateChanged(new PlaybackSnapshot(track3, PlaybackState.Playing, TimeSpan.Zero, track3.Duration, 0.8));
        harness.Audio.RaiseTrackTransitioned(new TrackTransitionedEventArgs(track2, track3, false));

        await harness.WaitUntilAsync(() => harness.ViewModel.Bookmarks.Any(b => b.Name == "Fresh T3"));

        Assert.True(t2Token.IsCancellationRequested);
        t2OptionsGate.TrySetResult();
        await harness.WaitForBackgroundWorkAsync();

        Assert.Equal(track3.Path, harness.Queue.Current?.Path);
        Assert.Equal("Fresh T3", Assert.Single(harness.ViewModel.Bookmarks).Name);
        Assert.Equal("C:\\art\\fresh-t3.png", harness.ViewModel.CurrentTrack?.ArtworkPath);
        Assert.Equal(track4.Path, harness.Audio.LastQueuedNext?.Path);
    }

    [Fact]
    public async Task ManualTrackChange_IgnoresStaleTransitionAndStalePlaybackEnded()
    {
        await using var harness = new MainViewModelHarness();
        var track1 = CreateTrack(1, "C:\\music\\t1.flac", "Track 1", "A", "Alb", 120);
        var track2 = CreateTrack(2, "C:\\music\\t2.flac", "Track 2", "A", "Alb", 120);
        var track3 = CreateTrack(3, "C:\\music\\t3.flac", "Track 3", "A", "Alb", 120);
        harness.Queue.Replace([track1, track2, track3]);

        // Select Track 3 manually before a stale TrackTransitioned(t1 -> t2) arrives.
        var entry3 = harness.ViewModel.Queue.Single(entry => entry.Track.Path == track3.Path);
        await harness.ViewModel.PlayHistoryTrackAsync(track3);
        harness.Queue.Select(entry3.Entry.Id);
        await harness.ViewModel.PlayHistoryTrackAsync(track3); // Ensure manual path sets Track 3

        harness.Queue.Replace([track1, track2, track3]);
        var targetEntry = harness.ViewModel.Queue.Single(e => e.Track.Path == track3.Path);
        harness.Audio.OnLoad = (_, _) => Task.CompletedTask;
        harness.ViewModel.PlayQueueEntryCommand.Execute(targetEntry);
        await harness.WaitUntilAsync(() => harness.Audio.LoadedTracks.LastOrDefault()?.Path == track3.Path);

        var stopCountBefore = harness.Audio.StopCount;
        // Stale transition from Track 1 -> Track 2 must be ignored because queue is already on Track 3.
        harness.Audio.RaiseTrackTransitioned(new TrackTransitionedEventArgs(track1, track2, false));
        await harness.WaitForBackgroundWorkAsync();

        Assert.Equal(track3.Path, harness.Queue.Current?.Path);
        Assert.Contains(harness.Log.Entries, entry => entry.Operation == "stale-track-transition-ignored");

        // Stale PlaybackEnded captured from an earlier generation while manual load is in-flight is ignored.
        var loadGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Audio.OnLoad = (_, ct) => loadGate.Task.WaitAsync(ct);
        harness.Queue.Select(harness.ViewModel.Queue.First().Entry.Id);
        harness.ViewModel.PlayQueueEntryCommand.Execute(harness.ViewModel.Queue.First());
        await harness.WaitUntilAsync(() => harness.Audio.LoadStartedCount > 1);

        // User skips via NextCommand while Track 1 load is awaiting: Track 1 is canceled, NOT marked failed.
        harness.Audio.OnLoad = (_, _) => Task.CompletedTask;
        harness.ViewModel.NextCommand.Execute(null);
        loadGate.TrySetCanceled(TestContext.Current.CancellationToken);
        await harness.WaitUntilAsync(() => harness.Audio.PlayedTracks.LastOrDefault()?.Path == track2.Path);
        await harness.WaitForBackgroundWorkAsync();

        Assert.Equal(stopCountBefore, harness.Audio.StopCount);
        Assert.DoesNotContain(harness.Log.Entries, entry => entry.Operation == "track-load-failed");
        Assert.DoesNotContain(harness.Log.Entries, entry => entry.Operation == "track-skipped");
    }

    [Fact]
    public async Task TrackTransitionedStepFailures_AreObservedAndDoNotBlockRemainingSteps()
    {
        await using var harness = new MainViewModelHarness();
        var track1 = CreateTrack(1, "C:\\music\\t1.flac", "Track 1", "A", "Alb", 120);
        var track2 = CreateTrack(2, "C:\\music\\t2.flac", "Track 2", "A", "Alb", 120);
        var track3 = CreateTrack(3, "C:\\music\\t3.flac", "Track 3", "A", "Alb", 120);
        harness.Queue.Replace([track1, track2, track3]);
        harness.Repository.SetBookmarks(track2.Id, [new PlaybackBookmark(5, track2.Id, "Bookmark 2", TimeSpan.FromSeconds(15), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)]);

        harness.Audio.OnSetPlaybackOptions = (_, _) => throw new InvalidOperationException("DSP options rejected");
        harness.Repository.OnRecordPlay = (_, _) => throw new IOException("Database temporarily locked");
        harness.Audio.OnQueueNext = (next, _) => next is not null ? throw new IOException("Preload file missing") : Task.CompletedTask;

        harness.Audio.RaiseTrackTransitioned(new TrackTransitionedEventArgs(track1, track2, false));
        await harness.WaitUntilAsync(() => harness.ViewModel.Bookmarks.Any(b => b.Name == "Bookmark 2"));
        await harness.WaitForBackgroundWorkAsync();

        Assert.Equal(track2.Path, harness.Queue.Current?.Path);
        Assert.Contains(harness.Log.Entries, entry => entry.Operation == "transition-options-failed");
        Assert.Contains(harness.Log.Entries, entry => entry.Operation == "record-play-failed");
        Assert.Contains(harness.Log.Entries, entry => entry.Operation == "predecode-next-failed");
        Assert.Contains("Could not preload next track", harness.ViewModel.StatusText);
    }

    [Fact]
    public async Task UnobservedSettingsWrites_ObserveErrorsAndFlushOnShutdown()
    {
        await using var harness = new MainViewModelHarness();

        // 1) Failure in property-setter settings write is logged and surfaced to StatusText.
        harness.Settings.OnUpdate = (_, _) => throw new IOException("Disk full");
        harness.ViewModel.AnimationsEnabled = false;
        await harness.WaitUntilAsync(() => harness.Log.Entries.Any(e => e.Operation == "persist-failed"));

        Assert.Contains("Could not save AnimationsEnabled", harness.ViewModel.StatusText);

        // 2) In-flight slow settings write is awaited/flushed before ShutdownAsync finishes.
        var updateStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var persistedBeforeSave = false;

        harness.Settings.OnUpdate = async (settings, _) =>
        {
            if (!settings.DebugMode)
                return;
            updateStarted.TrySetResult();
            await allowFinish.Task;
            persistedBeforeSave = true;
        };
        harness.Settings.OnSave = () =>
        {
            Assert.True(persistedBeforeSave);
            return Task.CompletedTask;
        };

        harness.ViewModel.DebugMode = true;
        await updateStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        var shutdownTask = harness.ViewModel.ShutdownAsync();
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.False(shutdownTask.IsCompleted);

        allowFinish.TrySetResult();
        await shutdownTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.True(persistedBeforeSave);
        Assert.True(harness.Settings.SaveCount >= 1);
    }

    [Fact]
    public async Task RecoverablePlaybackFailure_SkipsToNextPlayableTrack()
    {
        await using var harness = new MainViewModelHarness();
        var bad = CreateTrack(1, "C:\\music\\bad.flac", "Bad Track", "A", "Alb", 120);
        var good = CreateTrack(2, "C:\\music\\good.flac", "Good Track", "A", "Alb", 120);
        harness.Queue.Replace([bad, good]);

        harness.Audio.OnLoad = (track, _) =>
            track.Path == bad.Path ? throw new IOException("Corrupt header") : Task.CompletedTask;

        var firstEntry = harness.ViewModel.Queue.First();
        harness.ViewModel.PlayQueueEntryCommand.Execute(firstEntry);
        await harness.WaitUntilAsync(() => harness.Audio.PlayedTracks.Any(t => t.Path == good.Path));
        await harness.WaitForBackgroundWorkAsync();

        Assert.Equal(good.Path, harness.Queue.Current?.Path);
        Assert.Contains(harness.Log.Entries, entry => entry.Operation == "track-skipped");
        Assert.Contains("Skipped Bad Track", harness.ViewModel.StatusText);
    }

    [Fact]
    public async Task PlaybackEnded_WithStopAfterCurrent_ClearsStopModePersistsAndStops()
    {
        await using var harness = new MainViewModelHarness();
        var track1 = CreateTrack(1, "C:\\music\\t1.flac", "Track 1", "A", "Alb", 120);
        var track2 = CreateTrack(2, "C:\\music\\t2.flac", "Track 2", "A", "Alb", 120);
        harness.Queue.Replace([track1, track2]);

        harness.ViewModel.ToggleStopAfterCurrentCommand.Execute(null);
        Assert.True(harness.ViewModel.StopAfterCurrent);

        harness.Audio.RaisePlaybackEnded();
        await harness.WaitUntilAsync(() => harness.Audio.StopCount >= 1 && !harness.ViewModel.StopAfterCurrent);
        await harness.WaitForBackgroundWorkAsync();

        Assert.False(harness.ViewModel.StopAfterCurrent);
        Assert.False(harness.Settings.Current.StopAfterCurrent);
        Assert.Equal(track1.Path, harness.Queue.Current?.Path);
        Assert.Contains("completed", harness.ViewModel.UserNotice);
    }

    [Fact]
    public async Task BackgroundAudioAndTimerEvents_MarshalQueueAndCollectionsToRealWpfDispatcherThread()
    {
        var tcs = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            var uiThreadId = Environment.CurrentManagedThreadId;
            try
            {
                RunRealDispatcherScenario(dispatcher, uiThreadId);
                tcs.SetResult(null);
            }
            catch (Exception ex)
            {
                tcs.SetResult(ex);
            }
        })
        {
            IsBackground = true
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        var error = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        Assert.Null(error);
    }

    private static void RunRealDispatcherScenario(Dispatcher dispatcher, int uiThreadId)
    {
        var harness = new MainViewModelHarness(new WpfUiDispatcher(dispatcher));
        try
        {
            var track1 = CreateTrack(1, "C:\\music\\t1.flac", "Track 1", "A", "Alb", 120);
            var track2 = CreateTrack(2, "C:\\music\\t2.flac", "Track 2", "A", "Alb", 120);
            harness.Queue.Replace([track1, track2]);
            harness.Repository.SetBookmarks(track2.Id, [new PlaybackBookmark(1, track2.Id, "UI Bookmark", TimeSpan.FromSeconds(3), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)]);

            var offThreadViolations = new ConcurrentQueue<string>();
            void AssertUiThread(string source)
            {
                if (Environment.CurrentManagedThreadId != uiThreadId || !dispatcher.CheckAccess())
                    offThreadViolations.Enqueue($"{source} ran on thread {Environment.CurrentManagedThreadId} instead of {uiThreadId}");
            }

            harness.ViewModel.Queue.CollectionChanged += (_, _) => AssertUiThread("Queue.CollectionChanged");
            harness.ViewModel.QueueHistory.CollectionChanged += (_, _) => AssertUiThread("QueueHistory.CollectionChanged");
            harness.ViewModel.Bookmarks.CollectionChanged += (_, _) => AssertUiThread("Bookmarks.CollectionChanged");
            harness.ViewModel.OutputDevices.CollectionChanged += (_, _) => AssertUiThread("OutputDevices.CollectionChanged");
            harness.ViewModel.PropertyChanged += (_, e) => AssertUiThread($"PropertyChanged({e.PropertyName})");

            // Fire events from ThreadPool background threads while pumping the real WPF DispatcherFrame.
            var backgroundWork = Task.Run(async () =>
            {
                harness.Audio.RaiseTrackTransitioned(new TrackTransitionedEventArgs(track1, track2, false));
                harness.Audio.RaiseStateChanged(new PlaybackSnapshot(track2, PlaybackState.Playing, TimeSpan.FromSeconds(1), track2.Duration, 0.8));
                harness.Audio.RaiseOutputDevicesChanged(new AudioEndpointChangedEventArgs(AudioEndpointChangeKind.DefaultChanged, "default", "DAC"));
                await Task.Delay(50);
                harness.SleepTimer.StopAtEndOfTrack();
                harness.SleepTimer.NotifyTrackEnded();
            });

            var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
            while (DateTimeOffset.UtcNow < deadline
                   && (!backgroundWork.IsCompleted
                       || !harness.ViewModel.Bookmarks.Any(b => b.Name == "UI Bookmark")
                       || harness.Audio.StopCount == 0))
            {
                PumpDispatcher(dispatcher, TimeSpan.FromMilliseconds(20));
            }

            backgroundWork.GetAwaiter().GetResult();
            PumpDispatcher(dispatcher, TimeSpan.FromMilliseconds(50));

            Assert.Empty(offThreadViolations);
            Assert.Contains(harness.ViewModel.Bookmarks, b => b.Name == "UI Bookmark");
            Assert.True(harness.Audio.StopCount >= 1);

            // Shut down cleanly while pumping dispatcher.
            var shutdown = harness.ViewModel.ShutdownAsync();
            while (!shutdown.IsCompleted)
                PumpDispatcher(dispatcher, TimeSpan.FromMilliseconds(20));
            shutdown.GetAwaiter().GetResult();
        }
        finally
        {
            var dispose = harness.DisposeAsync().AsTask();
            while (!dispose.IsCompleted)
                PumpDispatcher(dispatcher, TimeSpan.FromMilliseconds(10));
            dispose.GetAwaiter().GetResult();
        }
    }

    private static void PumpDispatcher(Dispatcher dispatcher, TimeSpan duration)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(
            duration,
            DispatcherPriority.Background,
            (_, _) => frame.Continue = false,
            dispatcher);
        timer.Start();
        Dispatcher.PushFrame(frame);
        timer.Stop();
    }

    [Fact]
    public async Task ShutdownAsync_CancelsInFlightPlaybackIgnoresLateEventsAndUnsubscribesHandlers()
    {
        await using var harness = new MainViewModelHarness();
        var track1 = CreateTrack(1, "C:\\music\\t1.flac", "Track 1", "A", "Alb", 120);
        var track2 = CreateTrack(2, "C:\\music\\t2.flac", "Track 2", "A", "Alb", 120);
        harness.Queue.Replace([track1, track2]);

        var playGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken inFlightToken = default;
        harness.Repository.OnRecordPlay = (_, ct) =>
        {
            inFlightToken = ct;
            return playGate.Task.WaitAsync(ct);
        };

        harness.Audio.RaiseTrackTransitioned(new TrackTransitionedEventArgs(track1, track2, false));
        await harness.WaitUntilAsync(() => inFlightToken != default);

        await harness.ViewModel.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.True(inFlightToken.IsCancellationRequested);
        Assert.Contains(harness.Log.Entries, entry => entry.Category == "shutdown" && entry.Operation == "state-flushed");

        // Late events after shutdown must be completely ignored (handlers unsubscribed).
        var positionBefore = harness.ViewModel.PositionSeconds;
        var queueCountBefore = harness.ViewModel.Queue.Count;
        harness.Audio.RaiseStateChanged(new PlaybackSnapshot(track1, PlaybackState.Playing, TimeSpan.FromSeconds(99), track1.Duration, 0.5));
        harness.Audio.RaiseTrackTransitioned(new TrackTransitionedEventArgs(track2, track1, false));
        harness.Audio.RaisePlaybackEnded();
        harness.Queue.Add([CreateTrack(3, "C:\\music\\t3.flac", "Track 3", "A", "Alb", 120)]);

        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Equal(positionBefore, harness.ViewModel.PositionSeconds);
        Assert.Equal(queueCountBefore, harness.ViewModel.Queue.Count);
    }

    private static Track CreateTrack(
        long id,
        string path,
        string title,
        string artist,
        string album,
        double durationSeconds,
        string lyrics = "") =>
        new()
        {
            Id = id,
            Path = path,
            Title = title,
            Artist = artist,
            Album = album,
            AlbumArtist = artist,
            Genre = "Ambient",
            TrackNumber = (int)id,
            DiscNumber = 1,
            Year = 2026,
            Duration = TimeSpan.FromSeconds(durationSeconds),
            SampleRate = 44_100,
            BitsPerSample = 16,
            Channels = 2,
            Codec = "FLAC",
            Lyrics = lyrics
        };

    private sealed class MainViewModelHarness : IAsyncDisposable
    {
        private readonly string _rootPath;
        private readonly HttpClient _httpClient = new();
        private readonly DeveloperDiagnostics _diagnostics = new();
        private readonly ArtworkPropertyUpdateBatcher _artworkUpdates;
        private readonly PersistentArtworkThumbnailStore _thumbnailStore;
        private readonly ArtworkImageService _artworkImages;

        public MainViewModelHarness(IUiDispatcher? uiDispatcher = null, ILibraryRepository? libraryOverride = null,
            IMetadataEditService? metadataEditor = null, IPlaylistRepository? playlistOverride = null)
        {
            _rootPath = Path.Combine(Path.GetTempPath(), "dxm-vm-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_rootPath);
            var paths = new AppPaths(_rootPath);

            Settings = new FakeSettingsService();
            Repository = new FakeLibraryRepository();
            Playlists = new FakePlaylistRepository();
            Scanner = new FakeLibraryScanner();
            Artwork = new FakeArtworkCache();
            MetadataReader = new FakeTrackMetadataReader();
            Audio = new FakeAudioEngine();
            Queue = new PlaybackQueue();
            SleepTimer = new SleepTimerService();
            Shortcuts = new FakeShortcutService();
            SystemMedia = new FakeSystemMediaTransportService();
            Log = new FakeApplicationLog();

            _artworkUpdates = new ArtworkPropertyUpdateBatcher(action => action(), _diagnostics);
            _thumbnailStore = new PersistentArtworkThumbnailStore(paths, _diagnostics);
            _artworkImages = new ArtworkImageService(_diagnostics, _artworkUpdates, _thumbnailStore);

            var sqliteLib = new SqliteLibraryRepository(paths, Log);
            var decoderCaps = new AudioDecoderCapabilityService();

            var library = libraryOverride ?? Repository;
            ViewModel = new MainViewModel(
                Settings,
                library,
                playlistOverride ?? Playlists,
                Scanner,
                Artwork,
                MetadataReader,
                Audio,
                Queue,
                SleepTimer,
                Shortcuts,
                SystemMedia,
                Log,
                _diagnostics,
                _artworkUpdates,
                _artworkImages,
                new DiagnosticsBundleExporter(paths, Settings, Audio, sqliteLib, decoderCaps),
                new UserDataBackupService(paths, Settings, sqliteLib),
                new DuplicateDetectionService(library),
                decoderCaps,
                new ReplayGainAnalysisService(library, Audio),
                new LyricsDocumentService(Settings),
                new LrclibLyricsProvider(_httpClient, paths, Settings),
                metadataEditor ?? new FakeMetadataEditService(),
                new FakeMetadataMatchService(),
                new FakePlaylistFileService(),
                new FakePlaylistBackupService(),
                uiDispatcher ?? new ImmediateUiDispatcher(),
                () => UtcNow);
        }

        public FakeSettingsService Settings { get; }
        public FakeLibraryRepository Repository { get; }
        public FakePlaylistRepository Playlists { get; }
        public FakeLibraryScanner Scanner { get; }
        public FakeArtworkCache Artwork { get; }
        public FakeTrackMetadataReader MetadataReader { get; }
        public FakeAudioEngine Audio { get; }
        public PlaybackQueue Queue { get; }
        public SleepTimerService SleepTimer { get; }
        public FakeShortcutService Shortcuts { get; }
        public FakeSystemMediaTransportService SystemMedia { get; }
        public FakeApplicationLog Log { get; }
        public MainViewModel ViewModel { get; }
        public DateTimeOffset UtcNow { get; set; } = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

        public Task InvokeLoadLyricsAsync(Track track)
        {
            Audio.RaiseStateChanged(new PlaybackSnapshot(track, PlaybackState.Playing, TimeSpan.Zero, track.Duration, 0.8));
            return ViewModel.SelectLyricsSourceAsync(new LyricsDocument(track.Lyrics, "Embedded", LyricsSourceKind.Embedded));
        }

        public async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 4000)
        {
            var deadline = DateTimeOffset.UtcNow.AddMilliseconds(timeoutMs);
            while (!condition())
            {
                if (DateTimeOffset.UtcNow >= deadline)
                    throw new TimeoutException("Timed out waiting for test condition.");
                await Task.Delay(10);
            }
        }

        public Task WaitForBackgroundWorkAsync() => Task.Delay(60);

        public async ValueTask DisposeAsync()
        {
            await ViewModel.ShutdownAsync();
            SleepTimer.Dispose();
            _artworkImages.Dispose();
            _artworkUpdates.Dispose();
            _httpClient.Dispose();
            try
            {
                if (Directory.Exists(_rootPath))
                    Directory.Delete(_rootPath, recursive: true);
            }
            catch { }
        }
    }

    private sealed class ImmediateUiDispatcher : IUiDispatcher
    {
        public bool CheckAccess() => true;
        public void Post(Action action) => action();
        public Task InvokeAsync(Action action, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            action();
            return Task.CompletedTask;
        }
        public Task<T> InvokeAsync<T>(Func<T> func, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(func());
        }
    }

    private sealed class FakeApplicationLog : IApplicationLog
    {
        public ConcurrentQueue<LogRecord> Entries { get; } = new();

        public void Write(
            ApplicationLogLevel level,
            string category,
            string operation,
            IReadOnlyDictionary<string, object?>? data = null,
            Exception? exception = null) =>
            Entries.Enqueue(new LogRecord(level, category, operation, data, exception));

        public Task CompleteAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed record LogRecord(
        ApplicationLogLevel Level,
        string Category,
        string Operation,
        IReadOnlyDictionary<string, object?>? Data,
        Exception? Exception);

    private sealed class FakeSettingsService : ISettingsService
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        public AppSettings Current { get; private set; } = new();
        public event EventHandler<AppSettings>? Changed;
        public Func<AppSettings, CancellationToken, Task>? OnUpdate { get; set; }
        public Func<Task>? OnSave { get; set; }
        public int SaveCount { get; private set; }

        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public async Task SaveAsync(CancellationToken cancellationToken = default)
        {
            if (OnSave is not null) await OnSave();
            SaveCount++;
        }

        public async Task UpdateAsync(Action<AppSettings> update, CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken);
            try
            {
                update(Current);
                if (OnUpdate is not null)
                    await OnUpdate(Current, cancellationToken);
            }
            finally
            {
                _gate.Release();
            }
            Changed?.Invoke(this, Current);
        }

        public Task ExportAsync(string path, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ImportAsync(string path, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ResetAsync(SettingsResetScope scope, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FakeAudioEngine : IAudioEngine
    {
        private PlaybackSnapshot _snapshot = new(null, PlaybackState.Stopped, TimeSpan.Zero, TimeSpan.Zero, 0.82);

        public PlaybackSnapshot Snapshot => _snapshot;
        private AudioDiagnostics? _diagnostics;
        public int DiagnosticsReadCount { get; private set; }
        public AudioDiagnostics? Diagnostics
        {
            get { DiagnosticsReadCount++; return _diagnostics; }
            set => _diagnostics = value;
        }
        public event EventHandler<PlaybackSnapshot>? StateChanged;
        public event EventHandler<TrackTransitionedEventArgs>? TrackTransitioned;
        public event EventHandler? PlaybackEnded;
        public event EventHandler<AudioEndpointChangedEventArgs>? OutputDevicesChanged;

        public Func<AudioPlaybackOptions, CancellationToken, Task>? OnSetPlaybackOptions { get; set; }
        public Func<Track, CancellationToken, Task>? OnLoad { get; set; }
        public Func<Track?, CancellationToken, Task>? OnQueueNext { get; set; }

        public List<Track> LoadedTracks { get; } = [];
        public List<Track> PlayedTracks { get; } = [];
        public Track? LastQueuedNext { get; private set; }
        public int LoadStartedCount { get; private set; }
        public int StopCount { get; private set; }

        public void RaiseStateChanged(PlaybackSnapshot snapshot)
        {
            _snapshot = snapshot;
            StateChanged?.Invoke(this, snapshot);
        }

        public void RaiseTrackTransitioned(TrackTransitionedEventArgs args) =>
            TrackTransitioned?.Invoke(this, args);

        public void RaisePlaybackEnded() =>
            PlaybackEnded?.Invoke(this, EventArgs.Empty);

        public void RaiseOutputDevicesChanged(AudioEndpointChangedEventArgs args) =>
            OutputDevicesChanged?.Invoke(this, args);

        public Task<IReadOnlyList<AudioDeviceInfo>> GetOutputDevicesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AudioDeviceInfo>>([new AudioDeviceInfo("default", "Default DAC", true, "Active", "PCM")]);

        public Task<AudioDeviceCapabilities> GetDeviceCapabilitiesAsync(string deviceId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AudioDeviceCapabilities(deviceId, "Default DAC", new AudioFormatInfo(44_100, 16, 2, "Pcm"), [], true));

        public async Task LoadAsync(Track track, CancellationToken cancellationToken = default)
        {
            LoadStartedCount++;
            if (OnLoad is not null) await OnLoad(track, cancellationToken);
            LoadedTracks.Add(track);
            _snapshot = _snapshot with { Track = track, Duration = track.Duration, Position = TimeSpan.Zero };
        }

        public async Task QueueNextAsync(Track? track, CancellationToken cancellationToken = default)
        {
            if (OnQueueNext is not null) await OnQueueNext(track, cancellationToken);
            LastQueuedNext = track;
        }

        public Task PlayAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_snapshot.Track is not null) PlayedTracks.Add(_snapshot.Track);
            _snapshot = _snapshot with { State = PlaybackState.Playing };
            StateChanged?.Invoke(this, _snapshot);
            return Task.CompletedTask;
        }

        public Task PauseAsync(CancellationToken cancellationToken = default)
        {
            _snapshot = _snapshot with { State = PlaybackState.Paused };
            StateChanged?.Invoke(this, _snapshot);
            return Task.CompletedTask;
        }

        public Task UnloadAsync(CancellationToken cancellationToken = default)
        {
            StopCount++;
            LastQueuedNext = null;
            RaiseStateChanged(_snapshot with { State = PlaybackState.Stopped, Track = null, Position = TimeSpan.Zero, Duration = TimeSpan.Zero });
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken = default)
        {
            StopCount++;
            _snapshot = _snapshot with { State = PlaybackState.Stopped, Position = TimeSpan.Zero };
            StateChanged?.Invoke(this, _snapshot);
            return Task.CompletedTask;
        }

        public Task SeekAsync(TimeSpan position, CancellationToken cancellationToken = default)
        {
            _snapshot = _snapshot with { Position = position };
            StateChanged?.Invoke(this, _snapshot);
            return Task.CompletedTask;
        }

        public Task SetVolumeAsync(double volume, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetPlaybackOptionsAsync(AudioPlaybackOptions options, CancellationToken cancellationToken = default) =>
            OnSetPlaybackOptions is not null ? OnSetPlaybackOptions(options, cancellationToken) : Task.CompletedTask;

        public Task ConfigureOutputAsync(AudioOutputProfile profile, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeSystemMediaTransportService : ISystemMediaTransportService
    {
        public event EventHandler<MediaTransportCommandEventArgs>? CommandReceived
        {
            add { }
            remove { }
        }
        public bool IsAvailable => true;
        public string? Error => null;
        public int UpdateCalls { get; private set; }
        public PlaybackSnapshot? LastSnapshot { get; private set; }

        public void Attach(nint windowHandle) { }

        public void Update(PlaybackSnapshot snapshot, bool hasPrevious, bool hasNext)
        {
            UpdateCalls++;
            LastSnapshot = snapshot;
        }

        public void ResetCounts() => UpdateCalls = 0;
        public void Dispose() { }
    }

    private sealed class FakeLibraryRepository : ILibraryRepository
    {
        private readonly Dictionary<long, IReadOnlyList<PlaybackBookmark>> _bookmarks = [];
        public Func<long, CancellationToken, Task>? OnRecordPlay { get; set; }
        public Func<long, int, bool, CancellationToken, Task>? OnSetRating { get; set; }
        public IReadOnlyList<Track> AllTracks { get; set; } = [];
        public Func<string, CancellationToken, Task<IReadOnlyList<Track>>>? OnSearch { get; set; }
        public Func<IReadOnlyCollection<string>, CancellationToken, Task<IReadOnlyDictionary<string, Track>>>? OnGetByPaths { get; set; }

        public void SetBookmarks(long trackId, IReadOnlyList<PlaybackBookmark> bookmarks) =>
            _bookmarks[trackId] = bookmarks;

        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<Track?> GetByPathAsync(string path, CancellationToken cancellationToken = default) => Task.FromResult<Track?>(null);
        public Task<IReadOnlyDictionary<string, Track>> GetByPathsAsync(IReadOnlyCollection<string> paths, CancellationToken cancellationToken = default) =>
            OnGetByPaths?.Invoke(paths, cancellationToken)
            ?? Task.FromResult<IReadOnlyDictionary<string, Track>>(new Dictionary<string, Track>());
        public Task<IReadOnlyDictionary<string, LibraryFileStamp>> GetFileIndexAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, LibraryFileStamp>>(new Dictionary<string, LibraryFileStamp>());
        public Task UpsertAsync(Track track, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task UpsertBatchAsync(IReadOnlyCollection<Track> tracks, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ReconcileCueSheetAsync(string cueSheetPath, IReadOnlyCollection<Track> tracks, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RemoveMissingAsync(IReadOnlyCollection<string> roots, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task MarkMissingAsync(IReadOnlyCollection<string> paths, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RelinkAsync(string previousPath, Track replacement, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RelinkMissingAsync(long trackId, Track replacement, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RemoveTracksAsync(IReadOnlyCollection<long> trackIds, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<Track>> GetMissingAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<Track>>([]);
        public Task<long> CountUnderRootAsync(string root, CancellationToken cancellationToken = default) => Task.FromResult(0L);
        public Task<IReadOnlyList<Track>> GetAllAsync(CancellationToken cancellationToken = default) => Task.FromResult(AllTracks);
        public Task<IReadOnlyList<Track>> SearchAsync(string query, int limit = 250, CancellationToken cancellationToken = default) =>
            OnSearch?.Invoke(query, cancellationToken)
            ?? Task.FromResult<IReadOnlyList<Track>>(AllTracks.Where(track => track.Title.Contains(query, StringComparison.OrdinalIgnoreCase)).Take(limit).ToArray());
        public Task<IReadOnlyList<Track>> SearchStructuredAsync(LibrarySearchQuery query, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<Track>>([]);
        public Task<IReadOnlyList<Track>> GetRecentlyAddedAsync(int limit = 100, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<Track>>([]);
        public Task<LibraryStats> GetStatsAsync(CancellationToken cancellationToken = default) => Task.FromResult(new LibraryStats(0, 0, 0, TimeSpan.Zero));
        public Task SetRatingAsync(long trackId, int rating, bool loved, CancellationToken cancellationToken = default) =>
            OnSetRating?.Invoke(trackId, rating, loved, cancellationToken) ?? Task.CompletedTask;

        public Task RecordPlayAsync(long trackId, CancellationToken cancellationToken = default) =>
            OnRecordPlay is not null ? OnRecordPlay(trackId, cancellationToken) : Task.CompletedTask;

        public Task SaveBookmarkAsync(long trackId, TimeSpan position, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<TimeSpan?> GetBookmarkAsync(long trackId, CancellationToken cancellationToken = default) => Task.FromResult<TimeSpan?>(null);
        public Task<IReadOnlyList<PlaybackBookmark>> GetBookmarksAsync(long trackId, CancellationToken cancellationToken = default) =>
            Task.FromResult(_bookmarks.GetValueOrDefault(trackId) ?? []);
        public Task<PlaybackBookmark> CreateBookmarkAsync(long trackId, string name, TimeSpan position, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PlaybackBookmark(1, trackId, name, position, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
        public Task RenameBookmarkAsync(long bookmarkId, string name, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteBookmarkAsync(long bookmarkId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FakeArtworkCache : IArtworkCache
    {
        private readonly Dictionary<string, string?> _paths = new(StringComparer.OrdinalIgnoreCase);

        public Func<string, CancellationToken, Task<string?>>? OnGetOrCreate { get; set; }
        public void SetArtwork(string mediaPath, string? artworkPath) => _paths[mediaPath] = artworkPath;
        public bool IsManagedPath(string? path) => false;
        public Task<string?> StoreAsync(string mediaPath, DateTimeOffset modifiedAt, ReadOnlyMemory<byte> artwork, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public Task<string?> GetOrCreateAsync(string mediaPath, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return OnGetOrCreate?.Invoke(mediaPath, cancellationToken)
                ?? Task.FromResult(_paths.GetValueOrDefault(mediaPath));
        }
        public Task<ArtworkCacheStats> GetStatsAsync(CancellationToken cancellationToken = default) => Task.FromResult(new ArtworkCacheStats(0, 0, 0, 0));
        public Task ClearAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task PruneAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FakePlaylistRepository : IPlaylistRepository
    {
        public Task<IReadOnlyList<Playlist>> GetAllAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<Playlist>>([]);
        public Task<IReadOnlyList<PlaylistSummary>> GetSummariesAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<PlaylistSummary>>([]);
        public Task<Playlist?> GetAsync(long playlistId, CancellationToken cancellationToken = default) => Task.FromResult<Playlist?>(null);
        public Task<long> CreateManualAsync(string name, CancellationToken cancellationToken = default) => Task.FromResult(0L);
        public Task<long> CreateSmartAsync(string name, SmartPlaylistDefinition rules, CancellationToken cancellationToken = default) => Task.FromResult(0L);
        public Task<long> DuplicateAsync(long playlistId, string? name = null, CancellationToken cancellationToken = default) => Task.FromResult(0L);
        public Task UpdateSmartRulesAsync(long playlistId, SmartPlaylistDefinition rules, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RenameAsync(long playlistId, string name, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task UpdateDetailsAsync(long playlistId, string description, string? coverPath, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteAsync(long playlistId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ReplaceTracksAsync(long playlistId, IReadOnlyList<long> trackIds, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task AddTracksAsync(long playlistId, IReadOnlyList<long> trackIds, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task MoveTracksAsync(long playlistId, IReadOnlyList<long> trackIds, int destinationIndex, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<Track>> GetTracksAsync(long playlistId, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<Track>>([]);
        public Task<IReadOnlyList<long>> GetTrackIdsAsync(Playlist playlist, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<long>>([]);
    }

    private sealed class FakeLibraryScanner : ILibraryScanner
    {
        public bool IsScanning => false;
        public ScanLifecycleState State => ScanLifecycleState.Idle;
        public IReadOnlyList<LibrarySourceStatus> SourceStatuses => [];
        public event EventHandler<ScanProgress>? ProgressChanged { add { } remove { } }
        public event EventHandler<LibraryScanFailure>? FailureOccurred { add { } remove { } }
        public event EventHandler? SourceStatusesChanged { add { } remove { } }
        public event EventHandler<LibraryFilesChangedEventArgs>? FilesChanged;
        public void RaiseFilesChanged(params LibraryFileChange[] changes) =>
            FilesChanged?.Invoke(this, new LibraryFilesChangedEventArgs(changes));
        public event Action<string>? ArtworkChanged { add { } remove { } }
        public Task ScanAsync(IEnumerable<string> roots, IEnumerable<string>? excluded = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void Pause() { }
        public void Resume() { }
        public void Cancel() { }
        public void StartWatching(IEnumerable<string> roots, IEnumerable<string>? excluded = null) { }
        public void StopWatching() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeTrackMetadataReader : ITrackMetadataReader
    {
        public Task<Track> ReadAsync(string path, CancellationToken cancellationToken = default) =>
            Task.FromResult(CreateTrack(0, path, Path.GetFileNameWithoutExtension(path), "Unknown", "Unknown", 60));
    }

    private sealed class FakeShortcutService : IShortcutService
    {
        public event EventHandler<string>? ActionInvoked { add { } remove { } }
        public IReadOnlyList<ShortcutRegistrationResult> Registrations => [];
        public void Attach(nint windowHandle) { }
        public void Refresh(IEnumerable<ShortcutBinding> bindings) { }
        public bool TryGetInAppAction(ShortcutGesture gesture, out string action) { action = string.Empty; return false; }
        public void Dispose() { }
    }

    private sealed class FakeMetadataEditService : IMetadataEditService
    {
        public Task<MetadataEditResult> ApplyAsync(Track track, MetadataEditPatch patch, MetadataWriteMode mode, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task RestoreAsync(MetadataEditResult result, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FakeMetadataMatchService : IMetadataMatchService
    {
        public Task<IReadOnlyList<MetadataMatch>> SearchAsync(Track track, MetadataMatchProvider provider, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<MetadataMatch>>([]);
        public Task<ArtistProfile?> GetArtistProfileAsync(string artist, MetadataMatchProvider provider, CancellationToken cancellationToken = default) =>
            Task.FromResult<ArtistProfile?>(null);
    }

    private sealed class FakePlaylistFileService : IPlaylistFileService
    {
        public PlaylistImportReport? LastImportReport => null;
        public Task<long> ImportAsync(string path, CancellationToken cancellationToken = default) => Task.FromResult(0L);
        public Task ExportAsync(long playlistId, string path, PlaylistFormat format, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FakePlaylistBackupService : IPlaylistBackupService
    {
        public Task BackupAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
