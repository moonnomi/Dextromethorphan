using Dextromethorphan.App.ViewModels;
using Dextromethorphan.Core.Models;

namespace Dextromethorphan.Tests;

public sealed class PlaybackResumePolicyTests
{
    [Fact]
    public void SessionLookupKeepsFirstMatchingTrackAndIgnoresTheRestOfTheLibrary()
    {
        var original = new Track { Path = @"C:\music\one.flac", Title = "Original" };
        var duplicate = original with { Path = @"c:\MUSIC\ONE.flac", Title = "Duplicate" };
        var history = new Track { Path = @"C:\music\two.flac", Title = "History" };
        var unrelated = new Track { Path = @"C:\music\three.flac", Title = "Unrelated" };
        var matches = MainViewModel.FindSessionTracks(
            [original, duplicate, history, unrelated],
            [duplicate.Path, @"C:\missing.flac"],
            [history.Path]);

        Assert.Equal(2, matches.Count);
        Assert.Same(original, matches[duplicate.Path]);
        Assert.Same(history, matches[history.Path]);
        Assert.Same(history, MainViewModel.FindSessionTracks([history], [], [history.Path])[history.Path]);
        Assert.Empty(MainViewModel.FindSessionTracks([history], [], []));
    }

    [Fact]
    public void SessionPositionIsSavedOnlyForTheActiveQueueTrack()
    {
        Assert.Equal(
            42.5,
            MainViewModel.CurrentSessionPositionSeconds(
                @"C:\music\current.flac",
                @"c:\MUSIC\CURRENT.flac",
                TimeSpan.FromSeconds(42.5)));
    }

    [Fact]
    public void PositionFromAnotherTrackIsNeverSavedIntoTheSession()
    {
        Assert.Equal(
            0,
            MainViewModel.CurrentSessionPositionSeconds(
                @"C:\music\selected.flac",
                @"C:\music\previous.flac",
                TimeSpan.FromMinutes(2)));
    }

    [Fact]
    public void SessionWithoutAnActivePlaybackTrackStartsAtTheBeginning()
    {
        Assert.Equal(
            0,
            MainViewModel.CurrentSessionPositionSeconds(
                @"C:\music\selected.flac",
                null,
                TimeSpan.FromMinutes(2)));
    }
}
