using System.Windows.Threading;
using Dextromethorphan.App.ViewModels;
using Dextromethorphan.Core.Abstractions;
using Dextromethorphan.Core.Models;
using Dextromethorphan.Infrastructure.WordTiming;

namespace Dextromethorphan.Tests;

public sealed partial class LyricProvenanceAndMemoryTests
{
    private const string PlainLines = "[00:00.10]Hello world\n[00:02.00]Second line";
    private const string TimedLines = "[00:00.10]<00:00.20>Hello <00:00.60>world <00:01.00>\n[00:02.00]<00:02.10>Second <00:02.50>line <00:03.00>";

    [Fact]
    public async Task TimingWordsReplacesTheLinesAndLeavesTheFileAlone()
    {
        var ct = TestContext.Current.CancellationToken;
        var (track, lrc) = await SongWithLinesAsync(ct);
        await RunOnStaDispatcherAsync(async dispatcher =>
        {
            var timing = new FakeWordTiming();
            await using var h = await ProvenanceHarness.CreateAsync(_root, dispatcher, ct, wordTiming: timing);
            var vm = await PlayAsync(h, track);
            Assert.True(vm.CanTimeWords);
            Assert.False(vm.HasMadeWordTiming);

            vm.TimeWordsCommand.Execute(null);
            await h.WaitUntilAsync(() => vm.IsWordTimingBusy && vm.WordTimingProgress == .5);
            Assert.False(vm.CanTimeWords);
            Assert.Contains("Listening", vm.WordTimingText);
            timing.Finish.SetResult();
            await h.WaitUntilAsync(() => !vm.IsWordTimingBusy);
            Assert.Equal(["Hello ", "world "], vm.Lyrics[0].Words.Select(word => word.Text));
            Assert.True(vm.HasMadeWordTiming);
            Assert.False(vm.CanTimeWords);
            Assert.Equal(PlainLines, await File.ReadAllTextAsync(lrc, ct));
            Assert.Equal(PlainLines, vm.CurrentLyricsDocument!.Content);

            // Kept for the next time the song is opened, and moved along with the user's own offset.
            vm.LyricsOffsetMilliseconds = 500;
            Assert.Equal(TimeSpan.FromSeconds(1.5), vm.Lyrics[0].Line.Words[1].End);
            vm.ReloadLyricsCommand.Execute(null);
            await h.WaitUntilAsync(() => vm.ReloadLyricsCommand.CanExecute(null));
            Assert.True(vm.HasMadeWordTiming);

            vm.RemoveWordTimingCommand.Execute(null);
            Assert.False(vm.Lyrics[0].HasWords);
            Assert.True(vm.CanTimeWords);
        });
    }

    [Fact]
    public async Task StoppingOrFailingToTimeWordsKeepsTheLines()
    {
        var ct = TestContext.Current.CancellationToken;
        var (track, _) = await SongWithLinesAsync(ct);
        await RunOnStaDispatcherAsync(async dispatcher =>
        {
            var timing = new FakeWordTiming();
            await using var h = await ProvenanceHarness.CreateAsync(_root, dispatcher, ct, wordTiming: timing);
            var vm = await PlayAsync(h, track);
            vm.TimeWordsCommand.Execute(null);
            await h.WaitUntilAsync(() => vm.WordTimingProgress == .5);
            vm.CancelWordTimingCommand.Execute(null);
            await h.WaitUntilAsync(() => !vm.IsWordTimingBusy);
            Assert.True(vm.CanTimeWords);
            Assert.False(vm.Lyrics[0].HasWords);

            timing.Finish = new();
            timing.Finish.SetException(new WordTimingException("These lyrics don't look like English."));
            vm.TimeWordsCommand.Execute(null);
            await h.WaitUntilAsync(() => timing.Runs == 2 && !vm.IsWordTimingBusy);
            Assert.True(vm.CanTimeWords);
            Assert.False(vm.Lyrics[0].HasWords);
        });
    }

    [Fact]
    public async Task TheButtonStaysAndSaysWhyWhenLyricsCannotBeTimed()
    {
        var ct = TestContext.Current.CancellationToken;
        var (track, lrc) = await SongWithLinesAsync(ct);
        await File.WriteAllTextAsync(lrc, "[00:00.10]Привет\n[00:02.00]мир", ct);
        await RunOnStaDispatcherAsync(async dispatcher =>
        {
            var timing = new FakeWordTiming();
            await using var h = await ProvenanceHarness.CreateAsync(_root, dispatcher, ct, wordTiming: timing);
            var vm = await PlayAsync(h, track);
            Assert.True(vm.CanTimeWords);
            Assert.Contains("another language", vm.WordTimingProblem);
            vm.TimeWordsCommand.Execute(null);
            await dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.False(vm.IsWordTimingBusy);
            Assert.Equal(0, timing.Runs);
        });
    }

    [Fact]
    public async Task ADownloadShowsItsProgressAndThenTimesTheSong()
    {
        var ct = TestContext.Current.CancellationToken;
        var (track, _) = await SongWithLinesAsync(ct);
        await RunOnStaDispatcherAsync(async dispatcher =>
        {
            var timing = new FakeWordTiming { State = WordTimingFilesState.Missing };
            await using var h = await ProvenanceHarness.CreateAsync(_root, dispatcher, ct, wordTiming: timing);
            var vm = await PlayAsync(h, track);
            Assert.True(vm.CanDownloadWordTiming);
            Assert.False(vm.CanRemoveWordTimingFiles);
            var download = vm.DownloadWordTimingAsync(thenTime: true);
            await h.WaitUntilAsync(() => vm.WordTimingProgress == .25);
            Assert.Equal("Downloading… 40 of 160 MB", vm.WordTimingText);
            Assert.False(vm.CanDownloadWordTiming);
            vm.CancelWordTimingCommand.Execute(null);
            await download;
            Assert.Equal(0, timing.Runs);
            Assert.True(vm.CanDownloadWordTiming);

            timing.Fetched.SetResult();
            timing.Finish.SetResult();
            await vm.DownloadWordTimingAsync(thenTime: true);
            Assert.Equal(1, timing.Runs);
            Assert.True(vm.HasMadeWordTiming);
            Assert.True(vm.CanRemoveWordTimingFiles);

            await vm.RemoveWordTimingFilesAsync();
            Assert.True(vm.CanDownloadWordTiming);
            Assert.True(vm.HasMadeWordTiming);
        });
    }

    [Fact]
    public async Task FinishedWordsNeverCloseAnOpenLyricEditor()
    {
        var ct = TestContext.Current.CancellationToken;
        var (track, _) = await SongWithLinesAsync(ct);
        await RunOnStaDispatcherAsync(async dispatcher =>
        {
            var timing = new FakeWordTiming();
            await using var h = await ProvenanceHarness.CreateAsync(_root, dispatcher, ct, wordTiming: timing);
            var vm = await PlayAsync(h, track);
            vm.TimeWordsCommand.Execute(null);
            await h.WaitUntilAsync(() => vm.WordTimingProgress == .5);
            vm.ToggleLyricsEditorCommand.Execute(null);
            vm.LyricsEditorText = "half-finished";
            timing.Finish.SetResult();
            await h.WaitUntilAsync(() => !vm.IsWordTimingBusy);
            Assert.True(vm.LyricsEditorVisible);
            Assert.Equal("half-finished", vm.LyricsEditorText);
        });
    }

    private async Task<(Track Track, string Lyrics)> SongWithLinesAsync(CancellationToken ct)
    {
        var directory = Directory.CreateDirectory(Path.Combine(_root, "music")).FullName;
        var song = Path.Combine(directory, "song.flac");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "AudioFormats", "reference.flac"), song);
        var lyrics = Path.ChangeExtension(song, ".lrc");
        await File.WriteAllTextAsync(lyrics, PlainLines, ct);
        return (new Track { Path = song, Title = "Song", Artist = "Artist", Duration = TimeSpan.FromSeconds(10), HasLoadedLyrics = true, LyricsSource = LyricsOrigin.None }, lyrics);
    }

    private static async Task<MainViewModel> PlayAsync(ProvenanceHarness h, Track track)
    {
        h.Queue.Replace([track]);
        h.ViewModel.PlayQueueEntryCommand.Execute(h.ViewModel.Queue[0]);
        await h.WaitUntilAsync(() => h.ViewModel.Lyrics.Count == 2);
        return h.ViewModel;
    }

    private sealed class FakeWordTiming : IWordTimingService
    {
        private string? _stored;
        public TaskCompletionSource Finish { get; set; } = new();
        public int Runs { get; private set; }
        public string DefaultFolder => "models";
        public WordTimingFiles Inspect(string? folder = null) => new(folder ?? DefaultFolder, State, State == WordTimingFilesState.Ready ? [] : ["onnxruntime.dll", "separator.onnx", "aligner.onnx", "cmudict.dict", "letter-to-sound.npz"], State == WordTimingFilesState.Ready ? 122_000_000 : 0);
        public WordTimingFilesState State { get; set; } = WordTimingFilesState.Ready;
        public IReadOnlyList<WordTimingDownload> Downloads { get; } = [.. WordTimingDownloads.All.Select(source => source.Shown)];
        public TaskCompletionSource Fetched { get; set; } = new();
        public async Task DownloadAsync(IProgress<WordTimingDownloadProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            progress?.Report(new("Demucs", 40_000_000, 160_000_000, false));
            await Fetched.Task.WaitAsync(cancellationToken);
            State = WordTimingFilesState.Ready;
        }
        public Task RemoveDownloadsAsync() { State = WordTimingFilesState.Missing; return Task.CompletedTask; }
        public bool CanTime(SyncedLyrics lyrics) => LyricsToTime.CanTime(lyrics);
        public string? Problem(SyncedLyrics lyrics) => LyricsToTime.Problem(lyrics);
        public string? Load(Track track, string lyrics) => lyrics == PlainLines ? _stored : null;
        public void Forget(Track track, string lyrics) => _stored = null;
        public async Task<string> TimeAsync(Track track, string lyrics, IProgress<WordTimingProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            Runs++;
            await Task.Yield();
            progress?.Report(new(WordTimingStage.Listening, .5));
            await Finish.Task.WaitAsync(cancellationToken);
            return _stored = TimedLines;
        }
    }
}
