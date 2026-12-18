using System.Diagnostics;
using Dextromethorphan.App.WindowsIntegration;
using Dextromethorphan.Core.Models;
using Dextromethorphan.Infrastructure.Library;

namespace Dextromethorphan.App.ViewModels;

public sealed partial class MainViewModel
{
    private DiscordPresenceOptions _discordOptions = new();
    private DiscordPresencePublisher? _discordPublisher;
    private string _discordConnectionStatus = "Waiting for Discord desktop.";
    private Track? _discordTrack;
    private LyricLine? _discordLyricLine;
    private DiscordLyricBlock? _discordLyricBlock;
    private string? _discordLyricsTrackPath;
    private double _discordSpeed;
    private TimeSpan _discordDuration;
    private TimeSpan _discordPosition;
    private DateTimeOffset _discordAnchor;

    public bool DiscordPresenceEnabled { get => _discordOptions.Enabled; set => ConfigureDiscord(_discordOptions with { Enabled = value }); }
    public string DiscordApplicationId
    {
        get => _discordOptions.ApplicationId;
        set => ConfigureDiscord(_discordOptions with { ApplicationId = DiscordPresenceOptions.PublicId(value) });
    }
    public bool DiscordShareTitle { get => _discordOptions.ShareTitle; set => ConfigureDiscord(_discordOptions with { ShareTitle = value }); }
    public bool DiscordShareArtist { get => _discordOptions.ShareArtist; set => ConfigureDiscord(_discordOptions with { ShareArtist = value }); }
    public bool DiscordShareAlbum { get => _discordOptions.ShareAlbum; set => ConfigureDiscord(_discordOptions with { ShareAlbum = value }); }
    public bool DiscordShareTime { get => _discordOptions.ShareTime; set => ConfigureDiscord(_discordOptions with { ShareTime = value }); }
    public bool DiscordShareArtwork { get => _discordOptions.ShareArtwork; set => ConfigureDiscord(_discordOptions with { ShareArtwork = value }); }
    public bool DiscordShowArtworkFallback { get => _discordOptions.ShowArtworkFallback; set => ConfigureDiscord(_discordOptions with { ShowArtworkFallback = value }); }
    public bool DiscordShareSyncedLyric { get => _discordOptions.ShareSyncedLyric; set => ConfigureDiscord(_discordOptions with { ShareSyncedLyric = value }); }
    public bool DiscordLyricBlocksEnabled { get => _discordOptions.LyricBlocksEnabled; set => ConfigureDiscord(_discordOptions with { LyricBlocksEnabled = value }); }
    public int DiscordLyricBlockSeconds
    {
        get => _discordOptions.LyricBlockSeconds;
        set => ConfigureDiscord(_discordOptions with { LyricBlockSeconds = DiscordPresenceOptions.NormalizeLyricBlockSeconds(value) });
    }

    public bool DiscordShowGitHubButton { get => _discordOptions.ShowGitHubButton; set => ConfigureDiscord(_discordOptions with { ShowGitHubButton = value }); }
    public double DiscordUpdateDelaySeconds
    {
        get => _discordOptions.UpdateDelaySeconds;
        set => ConfigureDiscord(_discordOptions with { UpdateDelaySeconds = DiscordPresenceOptions.NormalizeUpdateDelay(value) });
    }

    public string DiscordPresenceStatus => IsSafeMode ? "Unavailable in Safe Mode. Nothing is shared."
        : !_discordOptions.Enabled ? "Off. Nothing is shared."
        : _discordOptions.ApplicationId.Length == 0 ? "Enter a valid numeric Application ID (17–20 digits). Nothing is shared."
        : _discordTrack is null ? "Ready. Only shared while music is playing."
        : _discordConnectionStatus;

    private void ConfigureDiscord(DiscordPresenceOptions options)
    {
        if (Equals(_discordOptions, options)) return;
        ApplyDiscordOptions(options);
        PersistSettings(s => s.DiscordPresence = options, nameof(DiscordPresenceEnabled));
    }

    private void LoadDiscordOptions() => ApplyDiscordOptions((_settings.Current.DiscordPresence ?? new()).Normalize());

    private void ApplyDiscordOptions(DiscordPresenceOptions options)
    {
        var previous = _discordOptions;
        _discordOptions = options;
        var disclosureChanged = previous != (options with
        {
            ShowGitHubButton = previous.ShowGitHubButton,
            UpdateDelaySeconds = previous.UpdateDelaySeconds,
            LyricBlocksEnabled = previous.LyricBlocksEnabled,
            LyricBlockSeconds = previous.LyricBlockSeconds
        });
        var buttonChanged = previous.ShowGitHubButton != options.ShowGitHubButton;
        var blockModeChanged = options.ShareSyncedLyric && previous.LyricBlocksEnabled != options.LyricBlocksEnabled;
        var windowChanged = options.ShareSyncedLyric && options.LyricBlocksEnabled && previous.LyricBlockSeconds != options.LyricBlockSeconds;
        _discordPublisher?.SetUpdateDelay(options.UpdateDelaySeconds);
        // Privacy changes clear immediately. Width/link edits just replace the
        // latest pending activity. A delay-only edit doesn't publish anything.
        var clear = disclosureChanged || blockModeChanged;
        if (clear || buttonChanged || windowChanged) RefreshDiscord(clear, forceRefresh: buttonChanged || windowChanged);
        RaiseDiscordOptions();
    }

    private void RaiseDiscordOptions()
    {
        Raise(nameof(DiscordPresenceEnabled)); Raise(nameof(DiscordApplicationId)); Raise(nameof(DiscordShareTitle));
        Raise(nameof(DiscordShareArtist)); Raise(nameof(DiscordShareAlbum)); Raise(nameof(DiscordShareTime)); Raise(nameof(DiscordShareArtwork));
        Raise(nameof(DiscordShareSyncedLyric));
        Raise(nameof(DiscordLyricBlocksEnabled)); Raise(nameof(DiscordLyricBlockSeconds));
        Raise(nameof(DiscordShowArtworkFallback));
        Raise(nameof(DiscordShowGitHubButton)); Raise(nameof(DiscordUpdateDelaySeconds));
        Raise(nameof(DiscordPresenceStatus));
    }

    private void RefreshDiscord(bool configurationChanged = false, PlaybackSnapshot? presented = null, bool forceRefresh = false)
    {
        if (IsSafeMode || _isShuttingDown || !_discordOptions.Enabled || _discordOptions.ApplicationId.Length == 0)
        { StopDiscord(); return; }
        var snapshot = presented ?? _audio.Snapshot;
        if (snapshot.State != PlaybackState.Playing || snapshot.Track is null) { StopDiscord(); return; }
        var track = CurrentTrack is { } ui && string.Equals(ui.Path, snapshot.Track.Path, StringComparison.OrdinalIgnoreCase) ? ui : snapshot.Track;
        var ownsTimedLyrics = _discordOptions.ShareSyncedLyric && HasSyncedLyrics &&
            string.Equals(_discordLyricsTrackPath, track.Path, StringComparison.OrdinalIgnoreCase);
        var blockMode = _discordOptions.ShareSyncedLyric && _discordOptions.LyricBlocksEnabled;
        var lyric = ownsTimedLyrics && !blockMode ? _lyricTimeline?.PrimaryAt(snapshot.Position) : null;
        var block = ownsTimedLyrics && blockMode
            ? _lyricTimeline?.DiscordBlockAt(snapshot.Position, _discordOptions.LyricBlockSeconds, snapshot.Duration)
            : null;
        // Don't disclose a previous track or lyrics from a source no longer selected.
        var dropOldLyric = (_discordLyricLine is not null || _discordLyricBlock is not null) && !ownsTimedLyrics;
        var now = DateTimeOffset.UtcNow;
        var rate = double.IsFinite(snapshot.Speed) ? Math.Clamp(snapshot.Speed, .25, 4) : 1;
        long? blockUntil = block is null ? null : Stopwatch.GetTimestamp() +
            (long)Math.Ceiling((block.Until - snapshot.Position).TotalSeconds / rate * Stopwatch.Frequency);
        var timingUnchanged = !_discordOptions.ShareTime || (_discordSpeed.Equals(rate) && _discordDuration == snapshot.Duration &&
            Math.Abs((snapshot.Position - _discordPosition).TotalSeconds - (now - _discordAnchor).TotalSeconds * rate) < 2);
        var sameTrack = ReferenceEquals(track, _discordTrack);
        if (!configurationChanged && !forceRefresh && sameTrack && timingUnchanged &&
            ReferenceEquals(_discordLyricLine, lyric) && ReferenceEquals(_discordLyricBlock, block))
        {
            if (blockUntil is { } until) _discordPublisher?.RefreshBlockDeadline(until);
            return;
        }
        var wasIdle = _discordTrack is null;
        _discordLyricLine = lyric;
        _discordLyricBlock = block;
        _discordTrack = track;
        // A repeated block shouldn't send an otherwise redundant timer update.
        if (!blockMode || !sameTrack || !timingUnchanged || configurationChanged)
        {
            _discordAnchor = now; _discordPosition = snapshot.Position;
            _discordSpeed = rate; _discordDuration = snapshot.Duration;
        }
        if (wasIdle || configurationChanged)
        {
            _discordConnectionStatus = "Connecting to Discord desktop…";
            Raise(nameof(DiscordPresenceStatus));
        }
        if (_discordPublisher is null)
        {
            _discordPublisher = new DiscordPresencePublisher(text => RunOnUi(() =>
            {
                if (_isShuttingDown || _discordConnectionStatus == text) return;
                _discordConnectionStatus = text;
                Raise(nameof(DiscordPresenceStatus));
            }));
            _discordPublisher.SetUpdateDelay(_discordOptions.UpdateDelaySeconds);
        }
        var coverKey = _discordOptions.ShareArtwork ? PublicAlbumKey.FromTags(track.Album, track.AlbumArtist, track.Artist) : null;
        _discordPublisher.Set(_discordOptions.ApplicationId, PresenceActivity.Create(_discordOptions, track,
            _discordPosition, _discordDuration, _discordSpeed, _discordAnchor, lyric?.Text, block?.Text), configurationChanged || dropOldLyric, coverKey,
            useFallbackTile: _discordOptions.ShareArtwork && _discordOptions.ShowArtworkFallback, lyricBlockUntil: blockUntil);
    }

    private void RefreshDiscordLyrics()
    {
        if (_discordOptions.Enabled && _discordOptions.ShareSyncedLyric) RefreshDiscord();
    }

    private void StopDiscord()
    {
        if (_discordTrack is null) return;
        _discordTrack = null;
        _discordLyricLine = null;
        _discordLyricBlock = null;
        _discordPublisher?.Set(null, null);
        Raise(nameof(DiscordPresenceStatus));
    }
}
