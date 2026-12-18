using System.Diagnostics;
using System.Net.Http;
using System.Text;
using Dextromethorphan.Core.Models;
using Dextromethorphan.Infrastructure.Library;

namespace Dextromethorphan.App.WindowsIntegration;

// The transport only sees these allow-listed, sanitized values, never Track or a playback path.
internal sealed record PresenceActivity(string Details, string? State, long? Start, long? End)
{
    public PublicAlbumCover? Cover { get; init; }
    public bool IsSyncedLyric { get; init; }
    public bool IsLyricBlock { get; init; }
    public bool UseFallbackTile { get; init; }
    public bool ShowGitHubButton { get; init; }

    public static PresenceActivity Create(DiscordPresenceOptions options, Track track, TimeSpan position, TimeSpan duration,
        double speed, DateTimeOffset now, string? currentLyric = null, string? currentBlock = null)
    {
        var title = options.ShareTitle ? SafeText(track.Title) : null;
        var artist = options.ShareArtist ? SafeText(track.Artist) : null;
        var album = options.ShareAlbum ? SafeText(track.Album) : null;
        var byline = artist is null ? album : album is null ? artist : Trim(artist + " · " + album);
        var details = title ?? "Listening to music";
        var blockMode = options.ShareSyncedLyric && options.LyricBlocksEnabled;
        var lyric = options.ShareSyncedLyric ? (blockMode ? currentBlock : FormatLyric(currentLyric)) : null;
        if (lyric is not null) byline = lyric;
        if (!options.ShareTime || duration <= TimeSpan.Zero)
            return new(details, byline, null, null) { IsSyncedLyric = lyric is not null, IsLyricBlock = blockMode && lyric is not null, ShowGitHubButton = options.ShowGitHubButton };
        speed = double.IsFinite(speed) ? Math.Clamp(speed, .25, 4) : 1;
        var length = Math.Clamp(duration.TotalSeconds, 0, 366 * 86400);
        var progress = Math.Clamp(position.TotalSeconds, 0, length);
        var current = now.ToUnixTimeSeconds();
        return new(details, byline, current - (long)Math.Round(progress / speed), current + (long)Math.Round((length - progress) / speed))
            { IsSyncedLyric = lyric is not null, IsLyricBlock = blockMode && lyric is not null, ShowGitHubButton = options.ShowGitHubButton };
    }

    internal static string? FormatLyric(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        const int limit = 72;
        var result = new StringBuilder(limit + 1);
        var separator = false;
        foreach (var rune in text.EnumerateRunes())
        {
            if (Rune.IsControl(rune) || Rune.IsWhiteSpace(rune))
            {
                separator = result.Length != 0;
                continue;
            }
            if (result.Length + (separator ? 1 : 0) + rune.Utf16SequenceLength > limit)
            {
                result.Append('\u2026');
                break;
            }
            if (separator) result.Append(' ');
            separator = false;
            result.Append(rune);
        }
        if (result.Length == 0) return null;
        return "\u266A " + result;
    }

    private static string? SafeText(string? source)
    {
        if (string.IsNullOrWhiteSpace(source)) return null;
        var value = source.Trim();
        // Broken tags can contain paths or URLs in lieu of music metadata. Omit rather than sharing them.
        if (value.Contains('\\') || value.StartsWith('/') || value.StartsWith("~/", StringComparison.Ordinal)
            || value.Contains(":/", StringComparison.Ordinal) || value.Contains("file:", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
            return null;
        return Trim(value);
    }

    private static string Trim(string value)
    {
        var result = new StringBuilder(128);
        foreach (var rune in value.EnumerateRunes())
        {
            if (result.Length + rune.Utf16SequenceLength > 126) break;
            if (Rune.IsControl(rune)) result.Append(' ');
            else result.Append(rune);
        }
        var field = result.ToString().Trim();
        // Discord rejects activity fields consisting of a single character.
        return field.Length == 1 ? "♪ " + field : field.Length == 0 ? "Music" : field;
    }
}

internal interface IPresenceSession : IAsyncDisposable
{
    Task Ended { get; }
    Task SetAsync(PresenceActivity? activity, CancellationToken cancellation);
}

internal sealed class DiscordPresencePublisher
{
    private readonly object _gate = new();
    private readonly SemaphoreSlim _signal = new(0, 1);
    private readonly Func<string, CancellationToken, Task<IPresenceSession>> _connect;
    private readonly Action<string> _status;
    private readonly TimeSpan _retry;
    private readonly TimeSpan? _spacing;
    private readonly DiscordActivityCadence _cadence = new();
    private readonly Task _worker;
    private string? _id;
    private PresenceActivity? _desired;
    private bool _stopping;
    private int _privacyGeneration;
    private long _version;
    private long? _lyricBlockUntil; // Monotonic local deadline; never serialized.
    private TimeSpan _updateDelay = TimeSpan.FromSeconds(DiscordPresenceOptions.DefaultUpdateDelaySeconds);
    private PublicAlbumKey? _coverKey;
    private PublicAlbumCover? _cover;
    private bool _coverAttempted;
    private bool _fallbackEnabled;
    private bool _fallbackReady;
    private CoverWork? _coverWork;
    private PublicAlbumCoverLookup? _coverLookup;

    // Test injection; normal releases use the bounded public catalog matcher.
    internal Func<PublicAlbumKey, CancellationToken, Task<PublicAlbumCover?>>? ResolveCoverAsync { get; init; }

    // Created lazily on the first valid, explicitly enabled, playing snapshot.
    internal DiscordPresencePublisher(Action<string> status, Func<string, CancellationToken, Task<IPresenceSession>>? connect = null,
        TimeSpan? retry = null, TimeSpan? spacing = null)
    {
        _status = status;
        _connect = connect ?? DiscordPipeSession.ConnectAsync;
        _retry = retry ?? TimeSpan.FromSeconds(20);
        _spacing = spacing;
        _worker = Task.Run(RunAsync);
    }

    public void Set(string? id, PresenceActivity? activity, bool privacyChanged = false,
        PublicAlbumKey? coverKey = null, bool useFallbackTile = false, long? lyricBlockUntil = null)
    {
        lock (_gate)
        {
            if (_stopping) return;
            if (activity is null || id is null) { coverKey = null; useFallbackTile = false; }
            if (activity is not { IsLyricBlock: true } || id is null) lyricBlockUntil = null;
            if (!privacyChanged && _id == id && Equals(_desired, activity)
                && _coverKey == coverKey && _fallbackEnabled == useFallbackTile)
            {
                if (lyricBlockUntil is { } until) RefreshBlockDeadlineLocked(until);
                return;
            }
            _lyricBlockUntil = lyricBlockUntil;
            if (privacyChanged || _id != id || activity is null) ++_privacyGeneration;
            if (privacyChanged || _id != id || _coverKey != coverKey || _fallbackEnabled != useFallbackTile)
            {
                CancelCoverLocked();
                _coverKey = coverKey;
                _cover = null;
                _coverAttempted = false;
                _fallbackEnabled = useFallbackTile;
                _fallbackReady = useFallbackTile && coverKey is null;
            }
            _id = id;
            _desired = activity;
            ++_version;
            SignalLocked();
        }
    }

    public void RefreshBlockDeadline(long until)
    {
        lock (_gate)
        {
            if (!_stopping && _desired is { IsLyricBlock: true })
                RefreshBlockDeadlineLocked(until);
        }
    }

    private void RefreshBlockDeadlineLocked(long until)
    {
        if (_lyricBlockUntil is { } previous && previous <= Stopwatch.GetTimestamp() && until > previous)
            SignalLocked(); // A fresh same-text window may now replace an expired unsent one.
        _lyricBlockUntil = until;
    }

    public void SetUpdateDelay(double seconds)
    {
        var delay = TimeSpan.FromSeconds(DiscordPresenceOptions.NormalizeUpdateDelay(seconds));
        lock (_gate)
        {
            if (_stopping || _updateDelay == delay) return;
            _updateDelay = delay;
            SignalLocked(); // Re-time pending work, without creating a new activity or reconnecting.
        }
    }

    public Task StopAsync()
    {
        lock (_gate)
        {
            _stopping = true; _desired = null; _lyricBlockUntil = null; ++_privacyGeneration; ++_version;
            CancelCoverLocked();
            _coverKey = null;
            _cover = null;
            SignalLocked();
            return _worker;
        }
    }

    private void SignalLocked()
    {
        if (_signal.CurrentCount == 0) _signal.Release();
    }

    private async Task RunAsync()
    {
        IPresenceSession? session = null;
        string? activeId = null, failedId = null;
        int seenPrivacy = 0;
        var wait = Timeout.InfiniteTimeSpan;
        long lastWrite = 0, lastFailure = 0;
        var clockStart = Stopwatch.GetTimestamp();
        PresenceActivity? lastContent = null;
        long sent = -1;
        while (true)
        {
            await _signal.WaitAsync(wait).ConfigureAwait(false);
            string? id; PresenceActivity? desired; bool stopping; int epoch; long version;
            PublicAlbumCover? cover;
            bool fallback;
            TimeSpan updateDelay;
            lock (_gate) (id, desired, stopping, epoch, version, cover, fallback, updateDelay) =
                (_id, _desired, _stopping, _privacyGeneration, _version, _cover, _fallbackReady, _updateDelay);
            wait = Timeout.InfiniteTimeSpan;
            try
            {
                if (session is not null && (stopping || desired is null || activeId != id || seenPrivacy != epoch || session.Ended.IsCompleted))
                {
                    if (session.Ended.IsCompleted)
                    {
                        lock (_gate) CancelCoverLocked();
                    }
                    else
                    {
                        using var clear = new CancellationTokenSource(TimeSpan.FromMilliseconds(650));
                        try { await session.SetAsync(null, clear.Token).ConfigureAwait(false); }
                        catch (Exception e) when (IsExpected(e)) { }
                    }
                    await session.DisposeAsync().ConfigureAwait(false);
                    activeId = null; session = null; sent = -1; lastWrite = 0;
                }
                if (stopping) return;
                if (desired is null || id is null) { failedId = null; continue; }
                if (session is null)
                {
                    if (id == failedId && _retry - Stopwatch.GetElapsedTime(lastFailure) is var backoff && backoff > TimeSpan.Zero)
                    { wait = backoff; continue; }
                    using var connect = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    session = await _connect(id, connect.Token).ConfigureAwait(false);
                    activeId = id; seenPrivacy = epoch; failedId = null; sent = -1;
                    _ = session.Ended.ContinueWith(_ => { lock (_gate) if (!_stopping) SignalLocked(); },
                        CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                }
                // Recheck consent/track after the await. Never publish a stale handshake-time snapshot.
                lock (_gate) if (version != _version || _stopping) { SignalLocked(); continue; }
                if (sent == version) continue;
                var now = Stopwatch.GetElapsedTime(clockStart);
                var changedLyric = desired.IsSyncedLyric && !desired.IsLyricBlock &&
                    !string.Equals(lastContent?.State, desired.State, StringComparison.Ordinal);
                var cool = _spacing is { } legacy
                    ? (lastWrite == 0 ? TimeSpan.Zero : legacy - Stopwatch.GetElapsedTime(lastWrite))
                    : _cadence.Delay(now, changedLyric, updateDelay, firstOnConnection: sent < 0);
                if (cool > TimeSpan.Zero) { wait = cool; continue; }
                // Re-check just before writing: paced work must never resurrect an
                // old line after the user disables sharing or changes tracks.
                lock (_gate)
                {
                    if (version != _version || _stopping || updateDelay != _updateDelay) { SignalLocked(); continue; }
                    // The rate gate may outlast a source-clock window. Drop that
                    // pending block, not a newer snapshot or an immediate clear.
                    if (_lyricBlockUntil is { } until && Stopwatch.GetTimestamp() >= until) continue;
                }
                _cadence.Record(now);
                using var write = new CancellationTokenSource(TimeSpan.FromMilliseconds(1600));
                var activity = cover is not null ? desired with { Cover = cover }
                    : fallback ? desired with { UseFallbackTile = true } : desired;
                try { await session.SetAsync(activity, write.Token).ConfigureAwait(false); }
                catch (DiscordRejectedException) when (cover is not null || fallback)
                {
                    // A missing registered asset (or refused public cover) should
                    // never break the previously working text, lyrics and timeline.
                    lastWrite = Stopwatch.GetTimestamp();
                    lock (_gate)
                    {
                        if (_privacyGeneration == epoch && ReferenceEquals(_cover, cover) && _fallbackReady == fallback)
                        {
                            _cover = null;
                            // Try the opted-in tile once after a rejected public image.
                            // If the tile itself is rejected, continue with text only.
                            _fallbackReady = cover is not null && _fallbackEnabled;
                            ++_version;
                            SignalLocked();
                        }
                    }
                    continue;
                }
                sent = version; lastWrite = Stopwatch.GetTimestamp(); lastContent = desired;
                _status("Activity accepted by Discord desktop.");
                TryStartCoverLookup(version);
            }
            catch (Exception e) when (IsExpected(e))
            {
                lock (_gate) CancelCoverLocked();
                if (session is not null) await session.DisposeAsync().ConfigureAwait(false);
                session = null; activeId = null; sent = -1; lastWrite = 0; failedId = id; lastFailure = Stopwatch.GetTimestamp();
                if (stopping) return;
                _status(e is DiscordRejectedException ? "Discord rejected the request. Check the Application ID." : "Waiting for Discord desktop. Reconnects automatically.");
                wait = _retry;
            }
        }
    }

    private void TryStartCoverLookup(long acceptedVersion)
    {
        lock (_gate)
        {
            // Do not look up anything if Discord hasn't accepted our current activity.
            if (_stopping || acceptedVersion != _version || _coverAttempted || _coverKey is null) return;
            _coverAttempted = true;
            var work = new CoverWork(_coverKey);
            _coverWork = work;
            _ = Task.Run(() => ResolveCoverAsyncCore(work));
        }
    }

    private async Task ResolveCoverAsyncCore(CoverWork work)
    {
        PublicAlbumCover? cover = null;
        Task? canceled;
        try
        {
            var token = work.Cancellation.Token;
            token.ThrowIfCancellationRequested();
            var resolve = ResolveCoverAsync;
            if (resolve is null)
            {
                lock (_gate) resolve = (_coverLookup ??= new PublicAlbumCoverLookup()).FindAsync;
            }
            cover = await resolve(work.Key, token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is HttpRequestException || IsExpected(error)) { }
        finally
        {
            lock (_gate)
            {
                canceled = work.Canceling;
                // A disabled setting, changed album, or disconnected client retires the pending operation.
                if (ReferenceEquals(_coverWork, work))
                {
                    _coverWork = null;
                    if (cover is not null || _fallbackEnabled)
                    {
                        _cover = cover;
                        _fallbackReady = cover is null;
                        ++_version;
                        SignalLocked();
                    }
                }
            }
            try { if (canceled is not null) await canceled.ConfigureAwait(false); }
            finally { work.Cancellation.Dispose(); }
        }
    }

    private void CancelCoverLocked()
    {
        if (_coverWork is not { } work) return;
        _coverWork = null;
        _coverAttempted = false;
        work.Canceling = work.Cancellation.CancelAsync();
    }

    private sealed class CoverWork(PublicAlbumKey key)
    {
        public PublicAlbumKey Key { get; } = key;
        public CancellationTokenSource Cancellation { get; } = new();
        public Task? Canceling { get; set; }
    }

    internal static bool IsExpected(Exception error) => error is System.IO.IOException or System.IO.InvalidDataException or
        OperationCanceledException or UnauthorizedAccessException or TimeoutException or System.Text.Json.JsonException or ObjectDisposedException;
}
