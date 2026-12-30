using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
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
using Dextromethorphan.Infrastructure.Settings;
using Dextromethorphan.Infrastructure.Storage;

namespace Dextromethorphan.Tests;

[Collection(WpfTestCollection.Name)]
public sealed partial class LyricProvenanceAndMemoryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "dxm-lyrics-prov-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task EmbeddedLyricsSurviveSidecarEditReloadRemovalAndReopen()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_root);
        var mediaDir = Path.Combine(_root, "music");
        Directory.CreateDirectory(mediaDir);
        var flacPath = Path.Combine(mediaDir, "song.flac");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "AudioFormats", "reference.flac"), flacPath);

        const string embeddedText = "[00:01.00]Genuine embedded lyrics";
        using (var tagFile = TagLib.File.Create(flacPath))
        {
            tagFile.Tag.Title = "Provenance Song";
            tagFile.Tag.Performers = ["Provenance Artist"];
            tagFile.Tag.Album = "Provenance Album";
            tagFile.Tag.Lyrics = embeddedText;
            tagFile.Save();
        }

        var lrcPath = Path.ChangeExtension(flacPath, ".lrc");
        await File.WriteAllTextAsync(lrcPath, "[00:01.00]Sidecar v1", ct);

        await RunOnStaDispatcherAsync(async dispatcher =>
        {
            await using var harness = await ProvenanceHarness.CreateAsync(_root, dispatcher, ct);
            var scanned = await new TagLibMetadataReader().ReadAsync(flacPath, ct);
            await harness.Repository.UpsertAsync(scanned, ct);
            var persisted = await harness.Repository.GetByPathAsync(flacPath, ct);
            Assert.NotNull(persisted);

            // 1. Scan with sidecar present -> sidecar wins initially, embedded remains intact.
            harness.Queue.Replace([persisted], 0);
            await dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
            harness.ViewModel.PlayQueueEntryCommand.Execute(harness.ViewModel.Queue[0]);
            await harness.WaitUntilAsync(() => harness.ViewModel.LyricsSources.Count >= 2);
            Assert.Equal("[00:01.00]Sidecar v1", harness.ViewModel.CurrentLyricsDocument?.Content);
            Assert.Contains(harness.ViewModel.LyricsSources, s => s.Kind == LyricsSourceKind.Embedded && s.Content == embeddedText);

            // 2. Edit sidecar -> reload -> edited sidecar wins, embedded remains intact.
            await File.WriteAllTextAsync(lrcPath, "[00:01.00]Sidecar v2", ct);
            harness.ViewModel.ReloadLyricsCommand.Execute(null);
            await harness.WaitUntilAsync(() => harness.ViewModel.CurrentLyricsDocument?.Content == "[00:01.00]Sidecar v2");
            Assert.Contains(harness.ViewModel.LyricsSources, s => s.Kind == LyricsSourceKind.Embedded && s.Content == embeddedText);

            // 3. Remove sidecar -> embedded lyrics remain available and deleted sidecar never reappears.
            await harness.ViewModel.RemoveCurrentLyricsAsync();
            Assert.False(File.Exists(lrcPath));
            Assert.Equal(LyricsSourceKind.Embedded, harness.ViewModel.CurrentLyricsDocument?.Kind);
            Assert.Equal(embeddedText, harness.ViewModel.CurrentLyricsDocument?.Content);
            Assert.DoesNotContain(harness.ViewModel.LyricsSources, s => s.Content.Contains("Sidecar", StringComparison.Ordinal));

            // 4. Reopen from repository -> genuine embedded lyrics still intact.
            var reopened = await harness.Repository.GetByPathAsync(flacPath, ct);
            Assert.NotNull(reopened);
            var docs = await new LyricsDocumentService(harness.Settings).DiscoverAsync(reopened, ct);
            var embeddedDoc = Assert.Single(docs);
            Assert.Equal(LyricsSourceKind.Embedded, embeddedDoc.Kind);
            Assert.Equal(embeddedText, embeddedDoc.Content);
        });
    }

    [Fact]
    public async Task SidecarOnlyTrackNeverPromotesDeletedSidecarToEmbedded()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_root);
        var mediaDir = Path.Combine(_root, "music");
        Directory.CreateDirectory(mediaDir);
        var flacPath = Path.Combine(mediaDir, "sidecar-only.flac");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "AudioFormats", "reference.flac"), flacPath);

        using (var tagFile = TagLib.File.Create(flacPath))
        {
            tagFile.Tag.Title = "Sidecar Only";
            tagFile.Tag.Lyrics = "";
            tagFile.Save();
        }

        var lrcPath = Path.ChangeExtension(flacPath, ".lrc");
        await File.WriteAllTextAsync(lrcPath, "[00:01.00]Temporary sidecar", ct);

        await RunOnStaDispatcherAsync(async dispatcher =>
        {
            await using var harness = await ProvenanceHarness.CreateAsync(_root, dispatcher, ct);
            var scanned = await new TagLibMetadataReader().ReadAsync(flacPath, ct);
            await harness.Repository.UpsertAsync(scanned, ct);
            var persisted = await harness.Repository.GetByPathAsync(flacPath, ct);
            Assert.NotNull(persisted);

            File.Delete(lrcPath);
            var docs = await new LyricsDocumentService(harness.Settings).DiscoverAsync(persisted, ct);
            Assert.Empty(docs);
        });
    }

    [Fact]
    public async Task AutomaticFallbackPrefersEmbeddedBeforeOnlineWhileExplicitOnlineChoicePersists()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_root);
        var mediaDir = Path.Combine(_root, "music");
        Directory.CreateDirectory(mediaDir);
        var flacPath = Path.Combine(mediaDir, "precedence.flac");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "AudioFormats", "reference.flac"), flacPath);

        const string embeddedText = "[00:01.00]Embedded precedence";
        using (var tagFile = TagLib.File.Create(flacPath))
        {
            tagFile.Tag.Title = "Precedence Song";
            tagFile.Tag.Performers = ["Precedence Artist"];
            tagFile.Tag.Album = "Precedence Album";
            tagFile.Tag.Lyrics = embeddedText;
            tagFile.Save();
        }

        await RunOnStaDispatcherAsync(async dispatcher =>
        {
            await using var harness = await ProvenanceHarness.CreateAsync(_root, dispatcher, ct, onlineEnabled: true);
            var scanned = await new TagLibMetadataReader().ReadAsync(flacPath, ct);
            await harness.Repository.UpsertAsync(scanned, ct);
            var track = await harness.Repository.GetByPathAsync(flacPath, ct);
            Assert.NotNull(track);

            // Seed a remembered online selection in settings/cache WITHOUT an explicit online user override,
            // simulating an earlier fallback or remembered online record while embedded is present.
            var onlineResults = await harness.OnlineLyrics.SearchAsync(track, ct);
            var onlineDoc = Assert.Single(onlineResults);
            await harness.OnlineLyrics.RememberSelectionAsync(track, onlineDoc, ct);

            // Automatic precedence (when user has NOT explicitly chosen OnlineCache as preferred):
            // Embedded must come before remembered OnlineCache per docs/LYRICS.md.
            harness.Queue.Replace([track], 0);
            await dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
            harness.ViewModel.PlayQueueEntryCommand.Execute(harness.ViewModel.Queue[0]);
            await harness.WaitUntilAsync(() => harness.ViewModel.LyricsSources.Any(s => s.Kind == LyricsSourceKind.OnlineCache));
            Assert.Equal(LyricsSourceKind.Embedded, harness.ViewModel.CurrentLyricsDocument?.Kind);

            // Now user explicitly selects OnlineCache in the UI -> selection persists across reload!
            await harness.ViewModel.SelectLyricsSourceAsync(onlineDoc);
            Assert.Equal(LyricsSourceKind.OnlineCache, harness.ViewModel.CurrentLyricsDocument?.Kind);

            harness.ViewModel.ReloadLyricsCommand.Execute(null);
            await harness.WaitUntilAsync(() => harness.ViewModel.LyricsSources.Count > 0);
            Assert.Equal(LyricsSourceKind.OnlineCache, harness.ViewModel.CurrentLyricsDocument?.Kind);
            Assert.Equal(onlineDoc.SourceId, harness.ViewModel.CurrentLyricsDocument?.SourceId);
        });
    }

    [Fact]
    public async Task TxtSidecarManualSelectionCueSegmentsOfflineLegacyAndWriteProtectionWork()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_root);
        var mediaDir = Path.Combine(_root, "cue-and-txt");
        Directory.CreateDirectory(mediaDir);
        var flacPath = Path.Combine(mediaDir, "album-image.flac");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "AudioFormats", "reference.flac"), flacPath);
        await File.WriteAllTextAsync(Path.Combine(mediaDir, "album-image.txt"), "Plain text sidecar", ct);
        var manualLrc = Path.Combine(mediaDir, "custom-manual.lrc");
        await File.WriteAllTextAsync(manualLrc, "[00:02.00]Manual selection", ct);

        await RunOnStaDispatcherAsync(async dispatcher =>
        {
            await using var harness = await ProvenanceHarness.CreateAsync(_root, dispatcher, ct);
            var cueTrack = new Track
            {
                Path = flacPath + "#track01",
                MediaPath = flacPath,
                CueSheetPath = Path.Combine(mediaDir, "album.cue"),
                SegmentStart = TimeSpan.Zero,
                SegmentEnd = TimeSpan.FromSeconds(5),
                Title = "Cue Track 1",
                Lyrics = "[00:01.00]Embedded cue lyrics",
                LyricsSource = LyricsOrigin.Embedded,
                HasLoadedLyrics = true,
                FileModifiedAt = DateTimeOffset.UtcNow,
                FileSize = 100
            };
            await harness.Repository.UpsertAsync(cueTrack, ct);

            // Browse projection returns HasLoadedLyrics = false, Lyrics = ""
            var browseRow = Assert.Single(await harness.Repository.GetAllAsync(ct));
            Assert.False(browseRow.HasLoadedLyrics);
            Assert.Equal("", browseRow.Lyrics);

            // Updating artwork/ReplayGain using unhydrated browseRow must NOT wipe stored lyrics in SQLite!
            await harness.Repository.UpsertAsync(browseRow with { ArtworkPath = "C:\\art\\cover.png", ReplayGainTrackDb = -3.2 }, ct);
            var hydrated = await harness.Repository.GetLyricsAsync(cueTrack.Path, ct);
            Assert.NotNull(hydrated);
            Assert.Equal("[00:01.00]Embedded cue lyrics", hydrated.Value.Lyrics);
            Assert.Equal(LyricsOrigin.Embedded, hydrated.Value.Source);

            // CUE track resolves .txt sidecar beside EffectiveMediaPath and keeps embedded lyrics.
            harness.Queue.Replace([browseRow], 0);
            await dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
            harness.ViewModel.PlayQueueEntryCommand.Execute(harness.ViewModel.Queue[0]);
            await harness.WaitUntilAsync(() => harness.ViewModel.LyricsSources.Count >= 2);
            Assert.Equal("Plain text sidecar", harness.ViewModel.CurrentLyricsDocument?.Content);

            // Manual selection wins and persists.
            await harness.ViewModel.ChooseLyricsFileAsync(manualLrc);
            Assert.Equal("[00:02.00]Manual selection", harness.ViewModel.CurrentLyricsDocument?.Content);

            // Offline legacy track: conservative fallback keeps stored text without crashing.
            var offlineLegacy = new Track
            {
                Path = Path.Combine(mediaDir, "offline-missing.flac"),
                Title = "Offline Legacy",
                Lyrics = "[00:05.00]Offline stored text",
                LyricsSource = LyricsOrigin.Legacy,
                HasLoadedLyrics = true
            };
            var offlineDocs = await new LyricsDocumentService(harness.Settings).DiscoverAsync(offlineLegacy, ct);
            var offlineDoc = Assert.Single(offlineDocs);
            Assert.Equal("[00:05.00]Offline stored text", offlineDoc.Content);
        });
    }

    [Fact]
    public async Task RapidTrackSkipsCancelStaleLyricLoads()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_root);
        await RunOnStaDispatcherAsync(async dispatcher =>
        {
            await using var harness = await ProvenanceHarness.CreateAsync(_root, dispatcher, ct);
            var slowTrack = new Track { Path = "C:\\music\\slow.flac", Title = "Slow", Lyrics = "[00:01.00]Slow lyrics", LyricsSource = LyricsOrigin.Embedded, HasLoadedLyrics = true };
            var fastTrack = new Track { Path = "C:\\music\\fast.flac", Title = "Fast", Lyrics = "[00:01.00]Fast lyrics", LyricsSource = LyricsOrigin.Embedded, HasLoadedLyrics = true };

            harness.Queue.Replace([slowTrack, fastTrack], 0);
            await dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
            harness.ViewModel.PlayQueueEntryCommand.Execute(harness.ViewModel.Queue[0]);
            harness.ViewModel.NextCommand.Execute(null);
            await harness.WaitUntilAsync(() =>
                harness.ViewModel.CurrentTrack?.Path == fastTrack.Path
                && harness.ViewModel.CurrentLyricsDocument?.Content == fastTrack.Lyrics);

            Assert.Equal(fastTrack.Lyrics, harness.ViewModel.CurrentLyricsDocument?.Content);
        });
    }

    [Theory]
    [InlineData("hit", "1 LRCLIB match found")]
    [InlineData("miss", "No LRCLIB matches found")]
    [InlineData("http-error", "LRCLIB search failed")]
    [InlineData("timeout", "LRCLIB search failed")]
    public async Task ManualSearchReportsResultInVisiblePaneWithoutChoosingIt(string outcome, string title)
    {
        var ct = TestContext.Current.CancellationToken;
        await RunOnStaDispatcherAsync(async dispatcher =>
        {
            var handler = new ManualSearchHandler(outcome);
            await using var h = await ProvenanceHarness.CreateAsync(_root, dispatcher, ct, onlineEnabled: true, lyricHandler: handler);
            var vm = h.ViewModel;
            var track = new Track { Path = Path.Combine(_root, "fixture.flac"), Title = "Fixture Song",
                Artist = "Fixture Artist", Album = "Fixture album", Duration = TimeSpan.FromSeconds(157),
                LyricsSource = LyricsOrigin.None, HasLoadedLyrics = true };
            h.Queue.Replace([track], 0);
            await dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
            vm.PlayQueueEntryCommand.Execute(vm.Queue[0]);
            await h.WaitUntilAsync(() => vm.CurrentTrack?.Path == track.Path && vm.LyricsStatus == "No lyrics found");
            var view = new Dextromethorphan.App.UI.Views.NowPlayingView { DataContext = vm };
            var panel = Assert.IsType<Dextromethorphan.App.UI.Controls.StatePresenter>(view.FindName("LyricsSearchState"));
            var expander = Assert.IsType<System.Windows.Controls.Expander>(view.FindName("LyricsSourceExpander"));
            var picker = Assert.IsType<System.Windows.Controls.ComboBox>(view.FindName("LyricsSourcePicker"));
            await dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.Equal("Search online", panel.ActionText);
            Assert.False(expander.IsExpanded);
            Assert.Equal(0, handler.Requests);
            var searchCommand = Assert.IsAssignableFrom<System.Windows.Input.ICommand>(panel.ActionCommand);
            Assert.True(searchCommand.CanExecute(null));
            searchCommand.Execute(null);
            await h.WaitUntilAsync(() => !vm.IsOnlineLyricsBusy && panel.Title == title);
            Assert.Equal(outcome == "miss" ? 2 : 1, handler.Requests);
            Assert.Null(vm.CurrentLyricsDocument);
            Assert.Empty(vm.Lyrics);
            Assert.False(h.Settings.Current.SelectedOnlineLyrics.ContainsKey(track.Path));
            Assert.Equal(outcome == "hit", expander.IsExpanded);
            Assert.Null(picker.SelectedItem);
            if (outcome == "hit")
            {
                var match = Assert.IsType<LyricsDocument>(Assert.Single(picker.Items.Cast<object>()));
                Assert.Equal(41305670, match.SourceId);
                // The pane exposes a choice, not an implicit selection. Reloading local
                // sources while that choice is pending must not discard or adopt it.
                vm.ReloadLyricsCommand.Execute(null);
                await h.WaitUntilAsync(() => vm.ReloadLyricsCommand.CanExecute(null));
                Assert.Single(vm.LyricsSources);
                Assert.Null(vm.CurrentLyricsDocument);
                Assert.Empty(panel.ActionText);
            }
            else
            {
                Assert.Empty(picker.Items);
                Assert.Equal(outcome == "miss" ? "Search online" : "Retry search", panel.ActionText);
            }
        });
    }

    [Fact]
    public async Task RestoringLyricChoiceAfterCancelKeepsPickerBoundAcrossTracks()
    {
        var ct = TestContext.Current.CancellationToken;
        await RunOnStaDispatcherAsync(async dispatcher =>
        {
            await using var h = await ProvenanceHarness.CreateAsync(_root, dispatcher, ct);
            var first = new Track { Path = Path.Combine(_root, "first.flac"), Title = "First fixture",
                Lyrics = "[00:01.00]First fixture cue", LyricsSource = LyricsOrigin.Embedded, HasLoadedLyrics = true };
            var second = first with { Path = Path.Combine(_root, "second.flac"), Title = "Second fixture",
                Lyrics = "[00:02.00]Second fixture cue" };
            var vm = h.ViewModel;
            var view = new Dextromethorphan.App.UI.Views.NowPlayingView { DataContext = vm };
            var picker = Assert.IsType<System.Windows.Controls.ComboBox>(view.FindName("LyricsSourcePicker"));
            h.Queue.Replace([first, second], 0);
            await dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
            vm.PlayQueueEntryCommand.Execute(vm.Queue[0]);
            await h.WaitUntilAsync(() => vm.CurrentLyricsDocument?.Content == first.Lyrics && picker.SelectedItem is not null);
            var property = System.Windows.Controls.ComboBox.SelectedItemProperty;
            var binding = picker.GetBindingExpression(property);
            Assert.NotNull(binding);
            view.RestoreCurrentLyricSource(picker);
            Assert.Same(binding, picker.GetBindingExpression(property));
            vm.NextCommand.Execute(null);
            await h.WaitUntilAsync(() => vm.CurrentLyricsDocument?.Content == second.Lyrics);
            await dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.Same(vm.CurrentLyricsDocument, picker.SelectedItem);
        });
    }

    [Fact]
    public async Task StaleLyricConfirmationsCannotRemoveOrReplaceTheIncomingTracksFile()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_root);
        await RunOnStaDispatcherAsync(async dispatcher =>
        {
            await using var h = await ProvenanceHarness.CreateAsync(_root, dispatcher, ct, onlineEnabled: true, lyricHandler: new ManualSearchHandler("hit"));
            var a = new Track { Path = Path.Combine(_root, "a.flac"), Title = "A", Duration = TimeSpan.FromSeconds(71), HasLoadedLyrics = true };
            var b = a with { Path = Path.Combine(_root, "b.flac"), Title = "B" };
            var sideA = Path.ChangeExtension(a.Path, ".lrc");
            var sideB = Path.ChangeExtension(b.Path, ".lrc");
            await File.WriteAllTextAsync(sideA, "[00:01.00]A", ct);
            await File.WriteAllTextAsync(sideB, "[00:01.00]B", ct);
            var vm = h.ViewModel;
            var view = new Dextromethorphan.App.UI.Views.NowPlayingView { DataContext = vm };
            h.Queue.Replace([a, b], 0);
            await dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
            vm.PlayQueueEntryCommand.Execute(vm.Queue[0]);
            await h.WaitUntilAsync(() => vm.CurrentLyricsDocument?.FilePath == sideA);
            var original = vm.CurrentLyricsDocument!;
            vm.FetchOnlineLyricsCommand.Execute(null);
            await h.WaitUntilAsync(() => !vm.IsOnlineLyricsBusy && vm.LyricsSources.Count == 2);
            var candidate = vm.LyricsSources.Single(s => s.Kind == LyricsSourceKind.OnlineCache);
            // A modal can dispatch this normal playback transition before confirming.
            vm.NextCommand.Execute(null);
            await h.WaitUntilAsync(() => vm.CurrentLyricsDocument?.FilePath == sideB);
            Assert.False(await view.TryRemoveConfirmedLyricsAsync(vm, a, original));
            Assert.False(await view.TryApplyConfirmedLyricsAsync(vm, a, candidate));
            Assert.True(File.Exists(sideA));
            Assert.True(File.Exists(sideB));
            Assert.False(h.Settings.Current.SelectedOnlineLyrics.ContainsKey(b.Path));
            Assert.Equal(sideB, vm.CurrentLyricsDocument?.FilePath);
            // A fresh confirmation on the displayed track still removes only the intended file.
            Assert.True(await view.TryRemoveConfirmedLyricsAsync(vm, b, vm.CurrentLyricsDocument!));
            Assert.False(File.Exists(sideB));
            Assert.True(File.Exists(sideA));
        });
    }

    [Fact]
    public async Task TimingAdjustmentStaysAppliedWhileSettingsWriteIsQueued()
    {
        var ct = TestContext.Current.CancellationToken;
        await RunOnStaDispatcherAsync(async dispatcher =>
        {
            await using var h = await ProvenanceHarness.CreateAsync(_root, dispatcher, ct);
            var track = new Track { Path = Path.Combine(_root, "offset.flac"), Title = "Offsets",
                Lyrics = "[00:01.00]A\n[00:07.00]B", LyricsSource = LyricsOrigin.Embedded,
                Duration = TimeSpan.FromSeconds(91), HasLoadedLyrics = true };
            var vm = h.ViewModel;
            h.Queue.Replace([track], 0);
            await dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
            vm.PlayQueueEntryCommand.Execute(vm.Queue[0]);
            await h.WaitUntilAsync(() => vm.Lyrics.Count == 2);
            var busy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var release = new ManualResetEventSlim(false);
            var competing = Task.Run(() => h.Settings.UpdateAsync(_ =>
            {
                busy.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(5), ct)) throw new TimeoutException("Fixture was not released.");
            }, ct), ct);
            try
            {
                await busy.Task.WaitAsync(TimeSpan.FromSeconds(4), ct);
                vm.LyricsOffsetMilliseconds = 950;
                Assert.Equal(950, vm.LyricsOffsetMilliseconds);
                Assert.Equal(TimeSpan.FromMilliseconds(1950), vm.Lyrics[0].Line.Start);
            }
            finally { release.Set(); await competing; }
            await h.WaitUntilAsync(() => h.Settings.Current.LyricOffsetsMilliseconds.GetValueOrDefault(track.Path) == 950);
            vm.SeekLyricCommand.Execute(vm.Lyrics[1]);
            await h.WaitUntilAsync(() => h.Audio.Snapshot.Position == TimeSpan.FromMilliseconds(7950));
        });
    }

    [Fact]
    public async Task TurningOffOnlineLookupRevokesUnselectedResultsAndKeepsLocalLyrics()
    {
        var ct = TestContext.Current.CancellationToken;
        await RunOnStaDispatcherAsync(async dispatcher =>
        {
            var http = new ManualSearchHandler("hit");
            await using var h = await ProvenanceHarness.CreateAsync(_root, dispatcher, ct, onlineEnabled: true, lyricHandler: http);
            var vm = h.ViewModel;
            var track = new Track { Path = Path.Combine(_root, "offline.flac"), Title = "Fixture Song",
                Artist = "Fixture Artist", Album = "Fixture album", Duration = TimeSpan.FromSeconds(157),
                Lyrics = "[00:01.00]Embedded fixture", LyricsSource = LyricsOrigin.Embedded, HasLoadedLyrics = true };
            h.Queue.Replace([track], 0);
            await dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
            vm.PlayQueueEntryCommand.Execute(vm.Queue[0]);
            await h.WaitUntilAsync(() => vm.CurrentLyricsDocument?.Kind == LyricsSourceKind.Embedded);
            vm.FetchOnlineLyricsCommand.Execute(null);
            await h.WaitUntilAsync(() => !vm.IsOnlineLyricsBusy && vm.LyricsSources.Count == 2);
            var stale = vm.LyricsSources.Single(s => s.Kind == LyricsSourceKind.OnlineCache);
            vm.OnlineLyricsEnabled = false;
            Assert.DoesNotContain(vm.LyricsSources, s => s.Kind == LyricsSourceKind.OnlineCache);
            await vm.SelectLyricsSourceAsync(stale);
            Assert.Equal(track.Lyrics, vm.CurrentLyricsDocument?.Content);
            Assert.False(h.Settings.Current.SelectedOnlineLyrics.ContainsKey(track.Path));
            Assert.Equal(1, http.Requests);
        });
    }

    private sealed class ManualSearchHandler(string outcome) : HttpMessageHandler
    {
        public int Requests { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            ++Requests;
            if (outcome == "timeout") throw new TaskCanceledException("Synthetic provider timeout");
            var exact = request.RequestUri?.AbsolutePath == "/api/get";
            var status = outcome switch { "hit" => HttpStatusCode.OK, "miss" when exact => HttpStatusCode.NotFound,
                "miss" => HttpStatusCode.OK, _ => HttpStatusCode.ServiceUnavailable };
            const string record = """{"id":41305670,"trackName":"Fixture Song","artistName":"Fixture Artist","albumName":"Fixture album","duration":157,"syncedLyrics":"[00:01.00]Fixture line"}""";
            return Task.FromResult(new HttpResponseMessage(status)
                { Content = new StringContent(outcome == "hit" ? record : "[]", Encoding.UTF8, "application/json") });
        }
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }

    private static async Task RunOnStaDispatcherAsync(Func<Dispatcher, Task> action)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.InvokeAsync(async () =>
            {
                try
                {
                    await action(dispatcher);
                    completion.TrySetResult();
                }
                catch (Exception ex)
                {
                    completion.TrySetException(ex);
                }
                finally
                {
                    dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
                }
            });
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        await completion.Task.WaitAsync(TimeSpan.FromSeconds(30));
        thread.Join(TimeSpan.FromSeconds(5));
    }

    private sealed class ProvenanceHarness : IAsyncDisposable
    {
        private readonly HttpClient _httpClient;
        private readonly DeveloperDiagnostics _diagnostics = new();
        private readonly ArtworkPropertyUpdateBatcher _artworkUpdates;
        private readonly PersistentArtworkThumbnailStore _thumbnailStore;
        private readonly ArtworkImageService _artworkImages;

        private ProvenanceHarness(
            JsonSettingsService settings,
            SqliteLibraryRepository repository,
            FakeAudioEngine audio,
            PlaybackQueue queue,
            LrclibLyricsProvider onlineLyrics,
            MainViewModel viewModel,
            HttpClient httpClient,
            ArtworkPropertyUpdateBatcher artworkUpdates,
            PersistentArtworkThumbnailStore thumbnailStore,
            ArtworkImageService artworkImages)
        {
            Settings = settings;
            Repository = repository;
            Audio = audio;
            Queue = queue;
            OnlineLyrics = onlineLyrics;
            ViewModel = viewModel;
            _httpClient = httpClient;
            _artworkUpdates = artworkUpdates;
            _thumbnailStore = thumbnailStore;
            _artworkImages = artworkImages;
        }

        public JsonSettingsService Settings { get; }
        public SqliteLibraryRepository Repository { get; }
        public FakeAudioEngine Audio { get; }
        public PlaybackQueue Queue { get; }
        public LrclibLyricsProvider OnlineLyrics { get; }
        public MainViewModel ViewModel { get; }

        public static async Task<ProvenanceHarness> CreateAsync(string root, Dispatcher dispatcher, CancellationToken ct, bool onlineEnabled = false, HttpMessageHandler? lyricHandler = null, IWordTimingService? wordTiming = null)
        {
            var paths = new AppPaths(Path.Combine(root, "app-data"));
            var settings = new JsonSettingsService(paths);
            await settings.InitializeAsync(ct);
            if (onlineEnabled)
                await settings.UpdateAsync(s => s.OnlineLyricsEnabled = true, ct);

            var log = new FakeApplicationLog();
            var repository = new SqliteLibraryRepository(paths, log);
            await repository.InitializeAsync(ct);
            var playlists = new SqlitePlaylistRepository(repository);
            var artwork = new ArtworkCache(paths, settings);
            var metadataReader = new TagLibMetadataReader();
            var scanner = new LibraryScanner(repository, metadataReader, artwork, paths);
            var audio = new FakeAudioEngine();
            var queue = new PlaybackQueue();
            var sleepTimer = new SleepTimerService();
            var shortcuts = new FakeShortcutService();
            var systemMedia = new FakeSystemMediaTransportService();
            var diagnostics = new DeveloperDiagnostics();
            var artworkUpdates = new ArtworkPropertyUpdateBatcher(action => dispatcher.BeginInvoke(action), diagnostics);
            var thumbnailStore = new PersistentArtworkThumbnailStore(paths, diagnostics);
            var artworkImages = new ArtworkImageService(diagnostics, artworkUpdates, thumbnailStore);
            var decoderCaps = new AudioDecoderCapabilityService();
            var httpClient = new HttpClient(lyricHandler ?? new FakeLrclibHandler());
            var onlineLyrics = new LrclibLyricsProvider(httpClient, paths, settings, TimeSpan.Zero);

            var vm = new MainViewModel(
                settings, repository, playlists, scanner, artwork, metadataReader, audio, queue,
                sleepTimer, shortcuts, systemMedia, log, diagnostics, artworkUpdates, artworkImages,
                new DiagnosticsBundleExporter(paths, settings, audio, repository, decoderCaps),
                new UserDataBackupService(paths, settings, repository),
                new DuplicateDetectionService(repository),
                decoderCaps,
                new ReplayGainAnalysisService(repository, audio),
                new LyricsDocumentService(settings),
                onlineLyrics,
                new TagLibMetadataEditService(metadataReader),
                new FakeMetadataMatchService(),
                new FakePlaylistFileService(),
                new FakePlaylistBackupService(),
                new WpfUiDispatcher(dispatcher),
                null,
                wordTiming: wordTiming);
            await vm.InitializeShellAsync();

            return new ProvenanceHarness(settings, repository, audio, queue, onlineLyrics, vm, httpClient, artworkUpdates, thumbnailStore, artworkImages);
        }

        public async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 4000)
        {
            var deadline = DateTimeOffset.UtcNow.AddMilliseconds(timeoutMs);
            while (!condition())
            {
                if (DateTimeOffset.UtcNow >= deadline)
                    throw new TimeoutException("Timed out waiting for test condition.");
                await Task.Delay(15);
                await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await ViewModel.ShutdownAsync();
            _artworkImages.Dispose();
            _artworkUpdates.Dispose();
            _httpClient.Dispose();
        }
    }

    private sealed class FakeLrclibHandler : HttpMessageHandler
    {
        private const string Json = """
            {
              "id": 99123,
              "trackName": "Precedence Song",
              "artistName": "Precedence Artist",
              "albumName": "Precedence Album",
              "duration": 10,
              "instrumental": false,
              "plainLyrics": "Online lyrics",
              "syncedLyrics": "[00:01.00]Online lyrics"
            }
            """;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(Json, Encoding.UTF8, "application/json")
            });
    }

    private sealed class FakeApplicationLog : IApplicationLog
    {
        public void Write(ApplicationLogLevel level, string category, string operation, IReadOnlyDictionary<string, object?>? data = null, Exception? exception = null) { }
        public Task CompleteAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FakeAudioEngine : IAudioEngine
    {
        private PlaybackSnapshot _snapshot = new(null, PlaybackState.Stopped, TimeSpan.Zero, TimeSpan.Zero, 0.8);
        public PlaybackSnapshot Snapshot => _snapshot;
        public AudioDiagnostics? Diagnostics => null;
        public event EventHandler<PlaybackSnapshot>? StateChanged;
        public event EventHandler<TrackTransitionedEventArgs>? TrackTransitioned { add { } remove { } }
        public event EventHandler? PlaybackEnded { add { } remove { } }
        public event EventHandler<AudioEndpointChangedEventArgs>? OutputDevicesChanged { add { } remove { } }
        public void RaiseStateChanged(PlaybackSnapshot snapshot) { _snapshot = snapshot; StateChanged?.Invoke(this, snapshot); }
        public Task<IReadOnlyList<AudioDeviceInfo>> GetOutputDevicesAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<AudioDeviceInfo>>([]);
        public Task<AudioDeviceCapabilities> GetDeviceCapabilitiesAsync(string deviceId, CancellationToken cancellationToken = default) => Task.FromResult(new AudioDeviceCapabilities(deviceId, "DAC", new AudioFormatInfo(44_100, 16, 2, "Pcm"), [], true));
        public Task LoadAsync(Track track, CancellationToken cancellationToken = default)
        {
            _snapshot = _snapshot with { Track = track, Duration = track.Duration, Position = TimeSpan.Zero };
            return Task.CompletedTask;
        }
        public Task QueueNextAsync(Track? track, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task PlayAsync(CancellationToken cancellationToken = default)
        {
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
        public Task StopAsync(CancellationToken cancellationToken = default)
        {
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
        public Task SetPlaybackOptionsAsync(AudioPlaybackOptions options, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ConfigureOutputAsync(AudioOutputProfile profile, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeSystemMediaTransportService : ISystemMediaTransportService
    {
        public event EventHandler<MediaTransportCommandEventArgs>? CommandReceived { add { } remove { } }
        public bool IsAvailable => false;
        public string? Error => null;
        public void Attach(nint windowHandle) { }
        public void Update(PlaybackSnapshot snapshot, bool hasPrevious, bool hasNext) { }
        public void Dispose() { }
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

    private sealed class FakeMetadataMatchService : IMetadataMatchService
    {
        public Task<IReadOnlyList<MetadataMatch>> SearchAsync(Track track, MetadataMatchProvider provider, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<MetadataMatch>>([]);
        public Task<ArtistProfile?> GetArtistProfileAsync(string artist, MetadataMatchProvider provider, CancellationToken cancellationToken = default) => Task.FromResult<ArtistProfile?>(null);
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
