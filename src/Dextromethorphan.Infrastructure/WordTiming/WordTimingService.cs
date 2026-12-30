using System.Security.Cryptography;
using System.Text;
using Dextromethorphan.Core.Abstractions;
using Dextromethorphan.Core.Lyrics;
using Dextromethorphan.Core.Models;
using Dextromethorphan.Infrastructure.Storage;

namespace Dextromethorphan.Infrastructure.WordTiming;

public sealed class WordTimingService(AppPaths paths, ISettingsService settings, HttpClient http, IApplicationLog? log = null) : IWordTimingService
{
    private static readonly UTF8Encoding Utf8 = new(false);

    // The models need most of a small graphics card. One song at a time.
    private readonly SemaphoreSlim _gate = new(1, 1);

    public string DefaultFolder => paths.WordTimingModels;

    private string Folder => settings.Current.WordTimingFolder is { Length: > 0 } chosen ? chosen : DefaultFolder;

    public WordTimingFiles Inspect(string? folder = null) => WordTimingFolder.Inspect(string.IsNullOrWhiteSpace(folder) ? Folder : folder);

    public bool CanTime(SyncedLyrics lyrics) => LyricsToTime.CanTime(lyrics);
    public string? Problem(SyncedLyrics lyrics) => LyricsToTime.Problem(lyrics);

    public IReadOnlyList<WordTimingDownload> Downloads { get; } = [.. WordTimingDownloads.All.Select(source => source.Shown)];

    public async Task DownloadAsync(IProgress<WordTimingDownloadProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (WordTimingFolder.Inspect(DefaultFolder).State == WordTimingFilesState.Unsupported) throw new WordTimingException("Word timing needs a 64-bit Intel or AMD computer.");
            await Task.Run(() => WordTimingDownloads.RunAsync(http, DefaultFolder, WordTimingDownloads.All, WordTimingFolder.Items, progress, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
        await settings.UpdateAsync(current => current.WordTimingFolder = "", cancellationToken).ConfigureAwait(false);
    }

    public async Task RemoveDownloadsAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try { WordTimingFolder.Remove(DefaultFolder); }
        finally { _gate.Release(); }
    }

    public string? Load(Track track, string lyrics)
    {
        try
        {
            var file = new FileInfo(StoredPath(track, lyrics));
            return file.Exists && file.Length <= LrcParser.MaximumContentLength ? File.ReadAllText(file.FullName, Utf8) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    public void Forget(Track track, string lyrics) => File.Delete(StoredPath(track, lyrics));

    // Tied to the exact text: edited lyrics are timed again rather than shown with stale times.
    private string StoredPath(Track track, string lyrics) => Path.Combine(paths.WordTimings,
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(track.Path.ToUpperInvariant() + "\n" + lyrics))) + ".lrc");

    public async Task<string> TimeAsync(Track track, string lyrics, IProgress<WordTimingProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            progress?.Report(new(WordTimingStage.Preparing, 0));
            void Warn(string text) => log?.Write(ApplicationLogLevel.Warning, "word-timing", "helper", new Dictionary<string, object?> { ["message"] = text });
            string timed;
            try { timed = await WordTimingHelper.TimeAsync(Folder, track, lyrics, true, progress, Warn, cancellationToken).ConfigureAwait(false); }
            catch (WordTimingHelper.StoppedException exception)
            {
                // A faulty graphics driver can take the whole process with it.
                Warn(exception.Message);
                timed = await WordTimingHelper.TimeAsync(Folder, track, lyrics, false, progress, Warn, cancellationToken).ConfigureAwait(false);
            }
            var target = StoredPath(track, lyrics);
            Directory.CreateDirectory(paths.WordTimings);
            var temporary = target + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                await File.WriteAllTextAsync(temporary, timed, Utf8, cancellationToken).ConfigureAwait(false);
                File.Move(temporary, target, true);
            }
            finally { File.Delete(temporary); }
            return timed;
        }
        finally { _gate.Release(); }
    }
}
