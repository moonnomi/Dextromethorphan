using Dextromethorphan.App.WindowsIntegration;
using Dextromethorphan.Core.Models;

namespace Dextromethorphan.Tests;

public sealed class SystemMediaTransportServiceTests
{
    [Fact]
    public void PausedSmallSeekUpdatesTimelineWithoutWaitingForPlaybackThrottle()
    {
        var now = DateTimeOffset.UtcNow;
        var adapter = new FakeControlsAdapter();
        using var service = new SystemMediaTransportService(adapter, () => now);
        var snapshot = new PlaybackSnapshot(
            CreateTrack("a.flac", "A", "B", "C", 60),
            PlaybackState.Paused, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(60), 1);
        service.Update(snapshot, false, false);
        now = now.AddMilliseconds(10);
        service.Update(snapshot with { Position = TimeSpan.FromSeconds(10.2) }, false, false);
        Assert.Equal(2, adapter.TimelineUpdateCount);
        Assert.Equal(TimeSpan.FromSeconds(10.2), adapter.LastPosition);
    }

    [Fact]
    public void Update_SuppressesUnchangedTransportMetadataAndPausedTimelineUpdates()
    {
        var now = new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
        var adapter = new FakeControlsAdapter();
        using var service = new SystemMediaTransportService(adapter, () => now);
        var track = CreateTrack("C:\\music\\a.flac", "Song A", "Artist A", "Album A", 180);

        service.Update(
            new PlaybackSnapshot(track, PlaybackState.Playing, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(180), 0.8),
            hasPrevious: false,
            hasNext: true);

        Assert.Equal(1, adapter.TransportApplyCount);
        Assert.Equal(1, adapter.MetadataSetCount);
        Assert.Equal(1, adapter.TimelineUpdateCount);

        // Routine 100ms ticks within the 500ms timeline interval must not spam COM updates.
        now = now.AddMilliseconds(100);
        service.Update(
            new PlaybackSnapshot(track, PlaybackState.Playing, TimeSpan.FromSeconds(1.1), TimeSpan.FromSeconds(180), 0.8),
            hasPrevious: false,
            hasNext: true);

        now = now.AddMilliseconds(100);
        service.Update(
            new PlaybackSnapshot(track, PlaybackState.Playing, TimeSpan.FromSeconds(1.2), TimeSpan.FromSeconds(180), 0.8),
            hasPrevious: false,
            hasNext: true);

        Assert.Equal(1, adapter.TransportApplyCount);
        Assert.Equal(1, adapter.MetadataSetCount);
        Assert.Equal(1, adapter.TimelineUpdateCount);

        // Pausing updates transport state and timeline once, then repeated paused ticks are suppressed.
        now = now.AddMilliseconds(100);
        service.Update(
            new PlaybackSnapshot(track, PlaybackState.Paused, TimeSpan.FromSeconds(1.2), TimeSpan.FromSeconds(180), 0.8),
            hasPrevious: false,
            hasNext: true);
        Assert.Equal(2, adapter.TransportApplyCount);
        Assert.Equal(1, adapter.MetadataSetCount);
        Assert.Equal(2, adapter.TimelineUpdateCount);

        now = now.AddSeconds(2);
        service.Update(
            new PlaybackSnapshot(track, PlaybackState.Paused, TimeSpan.FromSeconds(1.2), TimeSpan.FromSeconds(180), 0.8),
            hasPrevious: false,
            hasNext: true);
        Assert.Equal(2, adapter.TransportApplyCount);
        Assert.Equal(1, adapter.MetadataSetCount);
        Assert.Equal(2, adapter.TimelineUpdateCount);

        // Stopped at zero repeatedly does not spam timeline updates.
        service.Update(
            new PlaybackSnapshot(null, PlaybackState.Stopped, TimeSpan.Zero, TimeSpan.Zero, 0.8),
            hasPrevious: false,
            hasNext: false);
        Assert.Equal(3, adapter.TransportApplyCount);
        Assert.Equal(1, adapter.MetadataClearCount);
        Assert.Equal(3, adapter.TimelineUpdateCount);

        now = now.AddSeconds(1);
        service.Update(
            new PlaybackSnapshot(null, PlaybackState.Stopped, TimeSpan.Zero, TimeSpan.Zero, 0.8),
            hasPrevious: false,
            hasNext: false);
        Assert.Equal(3, adapter.TransportApplyCount);
        Assert.Equal(1, adapter.MetadataClearCount);
        Assert.Equal(3, adapter.TimelineUpdateCount);
    }

    [Fact]
    public void Update_PropagatesSeekJumpsAndIntervalTicksAndMetadataEdits()
    {
        var now = new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
        var adapter = new FakeControlsAdapter();
        using var service = new SystemMediaTransportService(adapter, () => now);
        var track = CreateTrack("C:\\music\\a.flac", "Song A", "Artist A", "Album A", 180);

        service.Update(
            new PlaybackSnapshot(track, PlaybackState.Playing, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(180), 0.8),
            hasPrevious: true,
            hasNext: true);
        Assert.Equal(1, adapter.TimelineUpdateCount);

        // Seek jump > 1.5s within 100ms updates timeline immediately.
        now = now.AddMilliseconds(100);
        service.Update(
            new PlaybackSnapshot(track, PlaybackState.Playing, TimeSpan.FromSeconds(45), TimeSpan.FromSeconds(180), 0.8),
            hasPrevious: true,
            hasNext: true);
        Assert.Equal(2, adapter.TimelineUpdateCount);
        Assert.Equal(TimeSpan.FromSeconds(45), adapter.LastPosition);

        // Backward seek within 100ms also updates timeline immediately.
        now = now.AddMilliseconds(100);
        service.Update(
            new PlaybackSnapshot(track, PlaybackState.Playing, TimeSpan.FromSeconds(44), TimeSpan.FromSeconds(180), 0.8),
            hasPrevious: true,
            hasNext: true);
        Assert.Equal(3, adapter.TimelineUpdateCount);
        Assert.Equal(TimeSpan.FromSeconds(44), adapter.LastPosition);

        // 500ms playback advance updates timeline.
        now = now.AddMilliseconds(500);
        service.Update(
            new PlaybackSnapshot(track, PlaybackState.Playing, TimeSpan.FromSeconds(44.5), TimeSpan.FromSeconds(180), 0.8),
            hasPrevious: true,
            hasNext: true);
        Assert.Equal(4, adapter.TimelineUpdateCount);

        // Tag edit on same track path updates metadata.
        var edited = track with { Title = "Song A (Remastered)" };
        service.Update(
            new PlaybackSnapshot(edited, PlaybackState.Playing, TimeSpan.FromSeconds(44.5), TimeSpan.FromSeconds(180), 0.8),
            hasPrevious: true,
            hasNext: true);
        Assert.Equal(2, adapter.MetadataSetCount);
        Assert.Equal("Song A (Remastered)", adapter.LastTitle);
    }

    [Fact]
    public void Dispose_DetachesAdapterAndIgnoresSubsequentUpdates()
    {
        var adapter = new FakeControlsAdapter();
        var service = new SystemMediaTransportService(adapter);
        Assert.True(service.IsAvailable);

        service.Dispose();
        Assert.False(service.IsAvailable);
        Assert.Equal(1, adapter.DetachCount);

        service.Update(
            new PlaybackSnapshot(CreateTrack("C:\\music\\a.flac", "A", "B", "C", 60), PlaybackState.Playing, TimeSpan.Zero, TimeSpan.FromSeconds(60), 0.8),
            hasPrevious: false,
            hasNext: false);
        Assert.Equal(0, adapter.TransportApplyCount);
    }

    private static Track CreateTrack(string path, string title, string artist, string album, double durationSeconds) =>
        new()
        {
            Id = 1,
            Path = path,
            Title = title,
            Artist = artist,
            Album = album,
            AlbumArtist = artist,
            Genre = "Electronic",
            TrackNumber = 1,
            DiscNumber = 1,
            Year = 2026,
            Duration = TimeSpan.FromSeconds(durationSeconds),
            SampleRate = 44_100,
            BitsPerSample = 16,
            Channels = 2,
            Codec = "FLAC"
        };

    private sealed class FakeControlsAdapter : SystemMediaTransportService.IControlsAdapter
    {
        public event EventHandler<MediaTransportCommandEventArgs>? CommandRequested
        {
            add { }
            remove { }
        }
        public int TransportApplyCount { get; private set; }
        public int MetadataSetCount { get; private set; }
        public int MetadataClearCount { get; private set; }
        public int TimelineUpdateCount { get; private set; }
        public int DetachCount { get; private set; }
        public string? LastTitle { get; private set; }
        public TimeSpan LastPosition { get; private set; }

        public void Initialize() { }

        public void ApplyTransportState(SystemMediaTransportService.TransportStateKey state) =>
            TransportApplyCount++;

        public void SetMusicMetadata(string title, string artist, string album)
        {
            MetadataSetCount++;
            LastTitle = title;
        }

        public void ClearMetadata() => MetadataClearCount++;

        public void UpdateTimeline(TimeSpan position, TimeSpan duration)
        {
            TimelineUpdateCount++;
            LastPosition = position;
        }

        public void DisableAndDetach() => DetachCount++;
    }
}
