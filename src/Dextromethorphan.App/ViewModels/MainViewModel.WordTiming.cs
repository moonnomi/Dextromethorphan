using Dextromethorphan.App.Lyrics;
using Dextromethorphan.Core.Abstractions;
using Dextromethorphan.Core.Lyrics;
using Dextromethorphan.Core.Models;

namespace Dextromethorphan.App.ViewModels;

public sealed partial class MainViewModel
{
    private readonly IWordTimingService? _wordTiming;
    private CancellationTokenSource? _wordTimingRun;
    private bool _canTimeWords, _isWordTimingBusy;
    private string? _wordTimedLyrics, _wordTimingProblem;
    private double _wordTimingProgress;
    private string _wordTimingText = "";
    private string? _wordTimingFolderProblem;

    public AsyncRelayCommand TimeWordsCommand { get; private set; } = null!;
    public RelayCommand CancelWordTimingCommand { get; private set; } = null!;
    public RelayCommand RemoveWordTimingCommand { get; private set; } = null!;
    public AsyncRelayCommand ResetWordTimingFolderCommand { get; private set; } = null!;

    /// <summary>These lyrics follow the song by line, and could follow it by word.</summary>
    public bool CanTimeWords => _canTimeWords && !IsWordTimingBusy && HasSyncedLyrics;
    /// <summary>Why the lyrics on screen can't be timed, or null. The button stays, so that it can say so.</summary>
    internal string? WordTimingProblem => _wordTimingProblem;
    /// <summary>The words on screen were timed here rather than by the lyric file.</summary>
    public bool HasMadeWordTiming => WordTimedLyrics is not null;
    internal string? WordTimedLyrics => HasLyrics ? _wordTimedLyrics : null;
    public bool IsWordTimingBusy { get => _isWordTimingBusy; private set { if (Set(ref _isWordTimingBusy, value)) { Raise(nameof(CanTimeWords)); Raise(nameof(CanDownloadWordTiming)); Raise(nameof(CanRemoveWordTimingFiles)); } } }
    public double WordTimingProgress { get => _wordTimingProgress; private set => Set(ref _wordTimingProgress, value); }
    public string WordTimingText { get => _wordTimingText; private set => Set(ref _wordTimingText, value); }

    internal bool IsWordTimingReady => InspectWordTiming()?.State == WordTimingFilesState.Ready;
    public bool HasChosenWordTimingFolder => _settings.Current.WordTimingFolder.Length > 0;
    internal IReadOnlyList<WordTimingDownload> WordTimingDownloads => _wordTiming?.Downloads ?? [];
    public bool CanDownloadWordTiming => !IsWordTimingBusy && InspectWordTiming()?.State is WordTimingFilesState.Missing or WordTimingFilesState.Damaged;
    /// <summary>Only files in the app's own folder are the app's to delete.</summary>
    public bool CanRemoveWordTimingFiles => !IsWordTimingBusy && !HasChosenWordTimingFolder && InspectWordTiming() is { Bytes: > 0 };
    public string WordTimingFolderText => InspectWordTiming()?.Folder ?? "";
    public string WordTimingFilesText => _wordTimingFolderProblem ?? (InspectWordTiming() is not { } files ? "Not available"
        : files.State switch
        {
            WordTimingFilesState.Ready => $"Ready · {files.Bytes / 1e6:0} MB",
            WordTimingFilesState.Unsupported => "Not available on this kind of processor",
            WordTimingFilesState.Damaged => "Some files are not the expected ones: " + string.Join(", ", files.Problems),
            _ when files.Bytes == 0 => "Not set up yet",
            _ => "Missing: " + string.Join(", ", files.Problems)
        });

    private void InitializeWordTiming()
    {
        TimeWordsCommand = new AsyncRelayCommand(_ => TimeWordsAsync());
        CancelWordTimingCommand = new RelayCommand(_ => _wordTimingRun?.Cancel());
        RemoveWordTimingCommand = new RelayCommand(_ => RemoveWordTiming());
        ResetWordTimingFolderCommand = new AsyncRelayCommand(_ => ChooseWordTimingFolderAsync(""));
    }

    internal WordTimingFiles? InspectWordTiming(string? folder = null) => _wordTiming?.Inspect(folder);

    internal void ShowWordTimingFolderProblem(string? problem)
    {
        _wordTimingFolderProblem = problem;
        Raise(nameof(WordTimingFilesText));
    }

    internal async Task ChooseWordTimingFolderAsync(string folder)
    {
        await _settings.UpdateAsync(settings => settings.WordTimingFolder = folder, _lifetime.Token);
        RaiseWordTimingFolder();
    }

    private void RaiseWordTimingFolder()
    {
        ShowWordTimingFolderProblem(null);
        Raise(nameof(WordTimingFolderText));
        Raise(nameof(HasChosenWordTimingFolder));
        Raise(nameof(CanDownloadWordTiming));
        Raise(nameof(CanRemoveWordTimingFiles));
    }

    private void RaiseWordTiming()
    {
        Raise(nameof(CanTimeWords));
        Raise(nameof(HasMadeWordTiming));
    }

    // Words timed earlier take the place of plain lines. Times written in the file itself always win.
    private SyncedLyrics ParseLyrics(LyricsDocument document, Track track)
    {
        var lyrics = LrcParser.Parse(document.Content);
        _wordTimedLyrics = null;
        _canTimeWords = _wordTiming?.CanTime(lyrics) == true;
        _wordTimingProblem = _canTimeWords ? _wordTiming!.Problem(lyrics) : null;
        if (!_canTimeWords || _wordTiming!.Load(track, document.Content) is not { } timed) return lyrics;
        var words = LrcParser.Parse(timed);
        if (words.Lines.Count == 0) return lyrics;
        _wordTimedLyrics = timed;
        _canTimeWords = false;
        return words;
    }

    private void ShowLyricsAgain()
    {
        // The next look at the document parses it anew. Never close an editor with unsaved words in it.
        _parsedLyrics = null;
        if (!LyricsEditorVisible && CurrentTrack is { } track && CurrentLyricsDocument is { } document) ApplyLyricsDocument(document, track);
    }

    private async Task TimeWordsAsync()
    {
        if (_wordTiming is null || IsWordTimingBusy || !CanTimeWords || CurrentTrack is not { } track
            || !IsDisplayingLyricsFor(track) || CurrentLyricsDocument is not { } document) return;
        if (WordTimingProblem is { } problem)
        {
            ShowNotice(problem);
            return;
        }
        await RunWordTimingAsync(track.Path, async run =>
        {
            await _wordTiming.TimeAsync(track, document.Content, new WordTimingReport<WordTimingProgress>(value => RunOnUi(() => ShowWordTimingProgress(run, track, value))), run.Token);
            if (IsDisplayingLyricsFor(track) && CurrentLyricsDocument?.Content == document.Content) ShowLyricsAgain();
            else ShowNotice($"{track.Title} now lights up word by word", ToastSeverity.Success);
        }, "The words could not be timed");
    }

    /// <summary>Fetches the files, then times the song that asked for them if it is still the one on screen.</summary>
    internal async Task DownloadWordTimingAsync(bool thenTime)
    {
        if (_wordTiming is null || IsWordTimingBusy) return;
        var track = CurrentTrack;
        var ready = await RunWordTimingAsync(null, async run =>
        {
            WordTimingText = "Connecting…";
            await _wordTiming.DownloadAsync(new WordTimingReport<WordTimingDownloadProgress>(value => RunOnUi(() => ShowWordTimingDownload(run, value))), run.Token);
        }, "The files could not be downloaded");
        RaiseWordTimingFolder();
        if (!ready) return;
        if (thenTime && track is not null && ReferenceEquals(track, CurrentTrack) && CanTimeWords) await TimeWordsAsync();
        else ShowNotice("Word timing is ready to use", ToastSeverity.Success);
    }

    internal async Task RemoveWordTimingFilesAsync()
    {
        if (_wordTiming is null || IsWordTimingBusy) return;
        await RunWordTimingAsync(null, _ => _wordTiming.RemoveDownloadsAsync(), "The files could not be removed");
        RaiseWordTimingFolder();
    }

    private async Task<bool> RunWordTimingAsync(string? path, Func<CancellationTokenSource, Task> work, string failure)
    {
        using var run = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _wordTimingRun = run;
        WordTimingProgress = 0;
        WordTimingText = "Getting ready…";
        IsWordTimingBusy = true;
        try
        {
            await work(run);
            return true;
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested) { }
        catch (WordTimingException exception) { ShowNotice(exception.Message, ToastSeverity.Warning); }
        catch (Exception exception)
        {
            _applicationLog.Write(ApplicationLogLevel.Warning, "word-timing", "failed", new Dictionary<string, object?> { ["path"] = path }, exception);
            ShowNotice(failure + " · " + exception.GetBaseException().Message, ToastSeverity.Error);
        }
        finally
        {
            _wordTimingRun = null;
            IsWordTimingBusy = false;
        }
        return false;
    }

    private void ShowWordTimingDownload(CancellationTokenSource run, WordTimingDownloadProgress value)
    {
        if (!ReferenceEquals(_wordTimingRun, run)) return;
        WordTimingProgress = value.Total > 0 ? (double)value.Bytes / value.Total : 1;
        WordTimingText = value.Preparing ? $"Setting up {value.Name}…" : $"Downloading… {value.Bytes / 1e6:0} of {value.Total / 1e6:0} MB";
    }

    private void ShowWordTimingProgress(CancellationTokenSource run, Track track, WordTimingProgress value)
    {
        if (!ReferenceEquals(_wordTimingRun, run)) return;
        WordTimingProgress = value.Fraction;
        var doing = value.Stage switch
        {
            WordTimingStage.Preparing => "Getting ready…",
            WordTimingStage.Listening => $"Listening… {value.Fraction:P0}",
            _ => "Matching words…"
        };
        WordTimingText = IsCurrentLyricsTrack(track) ? doing : $"{track.Title} · {doing}";
    }

    private void RemoveWordTiming()
    {
        if (!HasMadeWordTiming || CurrentTrack is not { } track || CurrentLyricsDocument is not { } document) return;
        try { _wordTiming!.Forget(track, document.Content); }
        catch (Exception exception) when (exception is System.IO.IOException or UnauthorizedAccessException)
        {
            ShowNotice("Word timing could not be removed · " + exception.Message, ToastSeverity.Error);
            return;
        }
        ShowLyricsAgain();
    }

    // Progress<T> would post to whichever thread made it; the dispatcher here is the view model's own.
    private sealed class WordTimingReport<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
