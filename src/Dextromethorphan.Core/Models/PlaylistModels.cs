namespace Dextromethorphan.Core.Models;

public enum PlaylistKind { Manual, Smart }
public enum PlaylistFormat { M3U8, PLS, XSPF }
public enum SmartRuleMatch { All, Any }

public enum SmartField
{
    Title, Artist, AlbumArtist, Album, Genre, Comment, Year, Rating, Loved,
    PlayCount, LastPlayed, DateAdded, Duration, Codec, Bitrate, SampleRate, Path
}

public enum SmartOperator
{
    Contains, NotContains, Equals, NotEquals, GreaterThan, GreaterOrEqual,
    LessThan, LessOrEqual, Before, After, IsTrue, IsFalse, InLastDays, NotInLastDays
}

public sealed record SmartRuleCondition
{
    public SmartField Field { get; init; }
    public SmartOperator Operator { get; init; }
    public string? Value { get; init; }
}

public sealed record SmartRuleGroup
{
    public SmartRuleMatch Match { get; init; } = SmartRuleMatch.All;
    public IReadOnlyList<SmartRuleCondition> Conditions { get; init; } = [];
    public IReadOnlyList<SmartRuleGroup> Groups { get; init; } = [];
}

public sealed record SmartPlaylistDefinition
{
    public SmartRuleGroup Root { get; init; } = new();
    public SmartField SortBy { get; init; } = SmartField.Title;
    public bool SortDescending { get; init; }
    public int? Limit { get; init; }
}

public sealed record Playlist
{
    public long Id { get; init; }
    public required string Name { get; init; }
    public PlaylistKind Kind { get; init; }
    public SmartPlaylistDefinition? Rules { get; init; }
    public string Description { get; init; } = "";
    public string? CoverPath { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
}

public sealed record PlaylistSummary(Playlist Playlist, int TrackCount, Track? RepresentativeTrack);

public static class PlaylistOrder
{
    // Destination is relative to the list after removing the selection.
    // Preserve playlist order even when the drag supplied IDs in a different order.
    public static IReadOnlyList<long> Move(IReadOnlyList<long> order, IReadOnlyList<long> ids, int destination)
    {
        var requested = ids.ToHashSet();
        var selected = new List<long>(ids.Count);
        var remaining = new List<long>(order.Count);
        foreach (var id in order)
            (requested.Contains(id) ? selected : remaining).Add(id);
        if (selected.Count == 0) return order;
        remaining.InsertRange(Math.Clamp(destination, 0, remaining.Count), selected);
        return remaining;
    }
}

public sealed record ImportedPlaylist
{
    public required string Name { get; init; }
    public IReadOnlyList<string> Locations { get; init; } = [];
}

public sealed record PlaylistImportReport(
    int TotalLocations,
    int ImportedTracks,
    int MissingLocations,
    IReadOnlyList<string> MissingPaths);

public sealed record PlaylistEditRequest(
    string Name,
    string Description,
    string? CoverPath,
    PlaylistKind Kind,
    SmartPlaylistDefinition? Rules);

public sealed record LibraryFileStamp(
    long Id,
    DateTimeOffset ModifiedAt,
    long Size,
    string? ArtworkPath = null,
    bool IsMissing = false);
