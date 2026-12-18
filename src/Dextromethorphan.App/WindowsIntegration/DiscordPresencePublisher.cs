using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Text;
using Dextromethorphan.Core.Models;
using Dextromethorphan.Infrastructure.Library;

namespace Dextromethorphan.App.WindowsIntegration;

// The transport only sees these allow-listed, sanitized values, never Track or a playback path.
internal sealed record PresenceActivity(string Details, string? State, long? Start, long? End)
{
    private const int TextByteLimit = 128; // Discord local RPC state/details field budget.
    private const string Note = "\u266A ";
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
        const char ellipsis = '\u2026';
        const int ellipsisBytes = 3;
        var result = new StringBuilder(limit + 1);
        var remaining = text.AsSpan();
        var bytes = Encoding.UTF8.GetByteCount(Note);
        var beforeEllipsis = 0;
        var separator = false;
        while (!remaining.IsEmpty)
        {
            var length = StringInfo.GetNextTextElementLength(remaining);
            var element = remaining[..length];
            remaining = remaining[length..];
            if (char.IsControl(element[0]) || char.IsWhiteSpace(element[0]))
            {
                separator = result.Length != 0;
                continue;
            }
            var extra = separator ? 1 : 0;
            var cost = Encoding.UTF8.GetByteCount(element) + extra;
            if (result.Length + extra + length > limit || bytes + cost > TextByteLimit)
            {
                result.Length = beforeEllipsis;
                if (beforeEllipsis > 0) result.Append(ellipsis);
                break;
            }
            if (separator) result.Append(' ');
            separator = false;
            result.Append(element);
            bytes += cost;
            if (bytes + ellipsisBytes <= TextByteLimit) beforeEllipsis = result.Length;
        }
        if (result.Length == 0) return null;
        return Note + result;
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
        var result = new StringBuilder(TextByteLimit);
        var remaining = value.AsSpan();
        var bytes = 0;
        while (!remaining.IsEmpty)
        {
            var length = StringInfo.GetNextTextElementLength(remaining);
            var element = remaining[..length];
            remaining = remaining[length..];
            var control = char.IsControl(element[0]);
            var cost = control ? 1 : Encoding.UTF8.GetByteCount(element);
            if (result.Length + (control ? 1 : length) > 126 || bytes + cost > TextByteLimit) break;
            if (control) result.Append(' ');
            else result.Append(element);
            bytes += cost;
        }
        var field = result.ToString().Trim();
        // Discord rejects activity fields consisting of a single character.
        return field.Length == 1 ? Note + field : field.Length == 0 ? "Music" : field;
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
    private readonly TimeSpan? _retry;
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
    private IpcWork? _ipcWork;

    // Only a connected, otherwise idle IPC session probes: no WPF timer or activity refresh loop.
    internal TimeSpan IdleProbeInterval { get; init; } = TimeSpan.FromSeconds(12);
    internal TimeSpan ProbeTimeout { get; init; } = TimeSpan.FromSeconds(2);

    // Test injection; normal releases use the bounded public catalog matcher.
    internal Func<PublicAlbumKey, CancellationToken, Task<PublicAlbumCover?>>? ResolveCoverAsync { get; init; }

    // Created lazily on the first valid, explicitly enabled, playing snapshot.
    internal DiscordPresencePublisher(Action<string> status, Func<string, CancellationToken, Task<IPresenceSession>>? connect = null,
        TimeSpan? retry = null, TimeSpan? spacing = null)
    {
        _status = status;
        _connect = connect ?? DiscordPipeSession.ConnectAsync;
        _retry = retry;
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
            if (privacyChanged || _id != id || activity is null)
            {
                ++_privacyGeneration;
                CancelIpcLocked();
            }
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
            CancelIpcLocked();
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

    private sealed class IpcWork(TimeSpan timeout)
    {
        public CancellationTokenSource Cancellation { get; } = new(timeout);
        public Task? Canceling { get; set; }
    }

    private IpcWork? BeginIpc(int epoch, TimeSpan timeout)
    {
        lock (_gate)
        {
            if (_stopping || _desired is null || epoch != _privacyGeneration) return null;
            return _ipcWork = new IpcWork(timeout);
        }
    }

    private async ValueTask FinishIpcAsync(IpcWork work)
    {
        Task? canceled;
        lock (_gate)
        {
            _ipcWork = null;
            canceled = work.Canceling;
        }
        try { if (canceled is not null) await canceled.ConfigureAwait(false); }
        finally { work.Cancellation.Dispose(); }
    }

    private void CancelIpcLocked()
    {
        if (_ipcWork is { Canceling: null } work)
            work.Canceling = work.Cancellation.CancelAsync();
    }

    private bool IsIpcRetired(int epoch)
    {
        lock (_gate) return _stopping || _desired is null || _privacyGeneration != epoch;
    }

    private async Task RunAsync()
    {
        IPresenceSession? session = null;
        string? activeId = null, failedId = null, refusedId = null;
        int seenPrivacy = 0, failedPrivacy = 0, failures = 0, consecutiveUnansweredProbes = 0;
        var wait = Timeout.InfiniteTimeSpan;
        var backoff = TimeSpan.Zero;
        long lastWrite = 0, lastFailure = 0, lastContact = 0, lastRefusal = 0;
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
                        if (!stopping && desired is not null && activeId == id && seenPrivacy == epoch)
                        {
                            // A real close outside a probe may be a different desktop instance.
                            consecutiveUnansweredProbes = 0;
                            throw (session as DiscordPipeSession)?.Failure ?? new System.IO.EndOfStreamException();
                        }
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
                    if (id != failedId || failedPrivacy != epoch) failures = 0;
                    else if (backoff - Stopwatch.GetElapsedTime(lastFailure) is var remaining && remaining > TimeSpan.Zero)
                    { wait = remaining; continue; }
                    var connect = BeginIpc(epoch, TimeSpan.FromSeconds(3));
                    if (connect is null) continue;
                    try { session = await _connect(id, connect.Cancellation.Token).ConfigureAwait(false); }
                    finally { await FinishIpcAsync(connect).ConfigureAwait(false); }
                    activeId = id; seenPrivacy = epoch; sent = -1;
                    lastContact = Stopwatch.GetTimestamp();
                    _ = session.Ended.ContinueWith(_ => { lock (_gate) if (!_stopping) SignalLocked(); },
                        CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                }
                // Never publish a stale handshake-time snapshot or an expired lyric block.
                bool expiredBlock;
                lock (_gate)
                {
                    if (version != _version || _stopping) { SignalLocked(); continue; }
                    expiredBlock = _lyricBlockUntil is { } until && Stopwatch.GetTimestamp() >= until;
                }
                if (sent == version || expiredBlock)
                {
                    // After one speculative recovery, don't keep tearing down a compatible
                    // endpoint that never echoes client-initiated PINGs. Ordinary EOF/CLOSE
                    // and subsequent activity acknowledgements still monitor the live pipe.
                    if (session is not DiscordPipeSession idlePipe || consecutiveUnansweredProbes >= 2) continue;
                    wait = IdleProbeInterval - Stopwatch.GetElapsedTime(lastContact);
                    if (wait > TimeSpan.Zero) continue;
                    wait = Timeout.InfiniteTimeSpan;
                    var probe = BeginIpc(epoch, ProbeTimeout);
                    if (probe is null) continue;
                    try { await idlePipe.PingAsync(probe.Cancellation.Token).ConfigureAwait(false); }
                    catch (Exception e) when (IsExpected(e) && IsIpcRetired(epoch))
                    {
                        // A pause/privacy change wakes the worker. Keep a still-open session
                        // until that iteration can send its unpaced clear before disposing.
                        continue;
                    }
                    catch (Exception e) when (IsExpected(e) && e is not DiscordPipeClosedException { RateLimited: true })
                    {
                        ++consecutiveUnansweredProbes;
                        // If the peer still appears connected, try one recovery. A second
                        // non-echo may only mean this client doesn't answer outbound PINGs.
                        if (consecutiveUnansweredProbes < 2 || idlePipe.Ended.IsCompleted) throw;
                        continue;
                    }
                    finally { await FinishIpcAsync(probe).ConfigureAwait(false); }
                    consecutiveUnansweredProbes = 0;
                    lastContact = Stopwatch.GetTimestamp();
                    wait = IdleProbeInterval;
                    continue;
                }
                var now = Stopwatch.GetElapsedTime(clockStart);
                var changedLyric = desired.IsSyncedLyric && !desired.IsLyricBlock &&
                    !string.Equals(lastContent?.State, desired.State, StringComparison.Ordinal);
                var cool = _spacing is { } legacy
                    ? (lastWrite == 0 ? TimeSpan.Zero : legacy - Stopwatch.GetElapsedTime(lastWrite))
                    : _cadence.Delay(now, changedLyric, updateDelay, firstOnConnection: sent < 0);
                // A command rejection does not mean the desktop disconnected. Keep the
                // last accepted card and wait before retrying the latest requested one.
                if (id == refusedId && DiscordActivityCadence.Window - Stopwatch.GetElapsedTime(lastRefusal) is var cooldown
                    && cooldown > cool) cool = cooldown;
                if (cool > TimeSpan.Zero) { wait = cool; continue; }
                // Re-check just before writing: paced work must never resurrect an
                // old line after the user disables sharing or changes tracks.
                lock (_gate)
                {
                    if (version != _version || _stopping || updateDelay != _updateDelay) { SignalLocked(); continue; }
                    // The rate gate may outlast a source-clock window. Drop that
                    // pending block, not a newer snapshot or an immediate clear.
                    if (_lyricBlockUntil is { } until && Stopwatch.GetTimestamp() >= until)
                    { SignalLocked(); continue; }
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
                    lastContact = lastWrite = Stopwatch.GetTimestamp();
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
                catch (DiscordRejectedException)
                {
                    refusedId = id;
                    lastRefusal = lastContact = lastWrite = Stopwatch.GetTimestamp();
                    _status("Discord rejected the activity. Waiting to retry.");
                    wait = DiscordActivityCadence.Window;
                    continue;
                }
                failedId = refusedId = null;
                failures = 0;
                sent = version; lastContact = lastWrite = Stopwatch.GetTimestamp(); lastContent = desired;
                if (session is DiscordPipeSession && consecutiveUnansweredProbes < 2) wait = IdleProbeInterval;
                _status("Activity accepted by Discord desktop.");
                TryStartCoverLookup(version);
            }
            catch (Exception e) when (IsExpected(e))
            {
                lock (_gate) if (epoch == _privacyGeneration) CancelCoverLocked();
                if (session is not null) await session.DisposeAsync().ConfigureAwait(false);
                session = null; activeId = null; sent = -1; lastWrite = 0;
                lock (_gate)
                {
                    if (_stopping) return;
                    if (_desired is null || epoch != _privacyGeneration) continue;
                }
                failedId = id; failedPrivacy = epoch; lastFailure = Stopwatch.GetTimestamp();
                failures = Math.Min(6, failures + 1);
                var rateLimited = e is DiscordPipeClosedException { RateLimited: true };
                var refused = e is DiscordRejectedException or DiscordPipeClosedException { InvalidApplication: true };
                backoff = rateLimited ? DiscordActivityCadence.Window
                    : _retry ?? TimeSpan.FromSeconds(refused ? 20 : Math.Min(20, 1 << (failures - 1)));
                _status(rateLimited ? "Discord limited activity updates. Waiting to retry."
                    : refused ? "Discord refused the connection. Check the Application ID."
                    : "Waiting for Discord desktop. Reconnects automatically.");
                wait = backoff;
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
