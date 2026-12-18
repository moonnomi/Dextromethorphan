using System.Diagnostics;
using System.Text;
using Dextromethorphan.Core.Models;

namespace Dextromethorphan.App.WindowsIntegration;

// The transport only sees these allow-listed, sanitized values, never Track or a playback path.
internal sealed record PresenceActivity(string Details, string? State, long? Start, long? End)
{
    public static PresenceActivity Create(DiscordPresenceOptions options, Track track, TimeSpan position, TimeSpan duration, double speed, DateTimeOffset now)
    {
        var title = options.ShareTitle ? SafeText(track.Title) : null;
        var artist = options.ShareArtist ? SafeText(track.Artist) : null;
        var album = options.ShareAlbum ? SafeText(track.Album) : null;
        var byline = artist is null ? album : album is null ? artist : Trim(artist + " · " + album);
        var details = title ?? "Listening to music";
        if (!options.ShareTime || duration <= TimeSpan.Zero) return new(details, byline, null, null);
        speed = double.IsFinite(speed) ? Math.Clamp(speed, .25, 4) : 1;
        var length = Math.Clamp(duration.TotalSeconds, 0, 366 * 86400);
        var progress = Math.Clamp(position.TotalSeconds, 0, length);
        var current = now.ToUnixTimeSeconds();
        return new(details, byline, current - (long)Math.Round(progress / speed), current + (long)Math.Round((length - progress) / speed));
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
    private readonly TimeSpan _spacing;
    private readonly Task _worker;
    private string? _id;
    private PresenceActivity? _desired;
    private bool _stopping;
    private int _privacyGeneration;
    private long _version;

    // Created lazily on the first valid, explicitly enabled, playing snapshot.
    internal DiscordPresencePublisher(Action<string> status, Func<string, CancellationToken, Task<IPresenceSession>>? connect = null,
        TimeSpan? retry = null, TimeSpan? spacing = null)
    {
        _status = status;
        _connect = connect ?? DiscordPipeSession.ConnectAsync;
        _retry = retry ?? TimeSpan.FromSeconds(20);
        _spacing = spacing ?? TimeSpan.FromSeconds(4);
        _worker = Task.Run(RunAsync);
    }

    public void Set(string? id, PresenceActivity? activity, bool privacyChanged = false)
    {
        lock (_gate)
        {
            if (_stopping || (!privacyChanged && _id == id && Equals(_desired, activity))) return;
            if (privacyChanged || _id != id || activity is null) ++_privacyGeneration;
            _id = id;
            _desired = activity;
            ++_version;
            SignalLocked();
        }
    }

    public Task StopAsync()
    {
        lock (_gate)
        {
            _stopping = true; _desired = null; ++_privacyGeneration; ++_version;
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
        long sent = -1;
        while (true)
        {
            await _signal.WaitAsync(wait).ConfigureAwait(false);
            string? id; PresenceActivity? desired; bool stopping; int epoch; long version;
            lock (_gate) (id, desired, stopping, epoch, version) = (_id, _desired, _stopping, _privacyGeneration, _version);
            wait = Timeout.InfiniteTimeSpan;
            try
            {
                if (session is not null && (stopping || desired is null || activeId != id || seenPrivacy != epoch || session.Ended.IsCompleted))
                {
                    if (!session.Ended.IsCompleted)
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
                if (lastWrite != 0 && _spacing - Stopwatch.GetElapsedTime(lastWrite) is var cool && cool > TimeSpan.Zero)
                { wait = cool; continue; }
                using var write = new CancellationTokenSource(TimeSpan.FromMilliseconds(1600));
                await session.SetAsync(desired, write.Token).ConfigureAwait(false);
                sent = version; lastWrite = Stopwatch.GetTimestamp();
                _status("Activity accepted by Discord desktop.");
            }
            catch (Exception e) when (IsExpected(e))
            {
                if (session is not null) await session.DisposeAsync().ConfigureAwait(false);
                session = null; activeId = null; sent = -1; lastWrite = 0; failedId = id; lastFailure = Stopwatch.GetTimestamp();
                if (stopping) return;
                _status(e is DiscordRejectedException ? "Discord rejected the request. Check the Application ID." : "Waiting for Discord desktop. Reconnects automatically.");
                wait = _retry;
            }
        }
    }

    internal static bool IsExpected(Exception error) => error is System.IO.IOException or System.IO.InvalidDataException or
        OperationCanceledException or UnauthorizedAccessException or TimeoutException or System.Text.Json.JsonException or ObjectDisposedException;
}
