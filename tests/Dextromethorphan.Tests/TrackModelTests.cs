using Dextromethorphan.Core.Models;

namespace Dextromethorphan.Tests;

public sealed class TrackModelTests
{
    [Fact]
    public void QualityTextDoesNotInventZeroBitDepth()
    {
        var track = new Track
        {
            Path = "sample.mp3",
            Title = "Sample",
            Codec = "mp3",
            SampleRate = 44_100
        };

        Assert.DoesNotContain("0-bit", track.QualityText, StringComparison.Ordinal);
        Assert.Contains("MP3", track.QualityText, StringComparison.Ordinal);
        Assert.Contains("44.1 kHz", track.QualityText, StringComparison.Ordinal);
    }

    [Fact]
    public void MetadataPresentationUsesReadableFallbacksAndChannelNames()
    {
        var track = new Track
        {
            Path = @"C:\Music\Album\Sample.flac",
            Title = "Sample",
            Artist = "Artist",
            Album = "Album",
            Codec = "flac",
            SampleRate = 96_000,
            BitsPerSample = 24,
            Channels = 2,
            Bitrate = 2_841,
            FileSize = 31_457_280,
            Duration = TimeSpan.FromMinutes(4.5)
        };

        Assert.Equal("2,841 kbps", track.BitrateText);
        Assert.Equal("Stereo", track.ChannelText);
        Assert.Equal("30 MB", track.FileSizeText);
        Assert.Contains("Sample by Artist", track.MetadataAutomationText);
        Assert.Contains("FLAC · 96 kHz · 24-bit", track.MetadataAutomationText);
        Assert.Contains(track.Path, track.MetadataAutomationText);
    }

    [Fact]
    public void MetadataPresentationDoesNotShowMisleadingZeroValues()
    {
        var track = new Track
        {
            Path = "unknown.audio",
            Title = "Unknown"
        };

        Assert.Equal("Unknown", track.BitrateText);
        Assert.Equal("Unknown", track.ChannelText);
        Assert.Equal("Unknown", track.FileSizeText);
        Assert.Equal("Unknown", track.YearText);
        Assert.Equal("Unknown", track.GenreText);
        Assert.Equal("Not tagged", track.ReplayGainDisplayText);
        Assert.Equal("0", track.PlayCountText);
    }

    [Fact]
    public void CueSegmentCopiesAndRoundTripsWithoutChangingOrdinaryTrackDefaults()
    {
        var ordinary = new Track { Path = "album.flac", Title = "Sample" };
        var cue = ordinary with
        {
            MediaPath = "disc.flac",
            CueSheetPath = "disc.cue",
            SegmentStart = TimeSpan.FromSeconds(10),
            SegmentEnd = TimeSpan.FromSeconds(25)
        };
        var json = System.Text.Json.JsonSerializer.Serialize(cue);
        var decoded = Assert.IsType<Track>(System.Text.Json.JsonSerializer.Deserialize<Track>(json));
        Assert.Equal(cue.MediaPath, decoded.MediaPath);
        Assert.Equal(cue.CueSheetPath, decoded.CueSheetPath);
        Assert.Equal(cue.SegmentStart, decoded.SegmentStart);
        Assert.Equal(cue.SegmentEnd, decoded.SegmentEnd);
        Assert.Equal("disc.flac", cue.EffectiveMediaPath);

        var cleared = cue with { SegmentEnd = null, SegmentStart = TimeSpan.Zero, MediaPath = null, CueSheetPath = null };
        Assert.Equal(ordinary, cleared);
        Assert.Equal(ordinary.GetHashCode(), cleared.GetHashCode());
        Assert.Equal(ordinary.Path, ordinary.EffectiveMediaPath);
        Assert.NotEqual(ordinary, ordinary with { SegmentEnd = TimeSpan.Zero });
        Assert.NotEqual(ordinary, ordinary with { MediaPath = "" });
        Assert.NotEqual(cue, cue with { SegmentEnd = TimeSpan.FromSeconds(30) });
    }
}
