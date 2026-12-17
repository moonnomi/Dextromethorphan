using System.IO;
using Dextromethorphan.Core.Models;

namespace Dextromethorphan.App.ViewModels;

/// <summary>
/// Maintains stable, lightweight library groups. Track slots never move during
/// watcher updates, so existing cards keep valid indexes and only groups touched
/// by the changed tracks are rebuilt.
/// </summary>
internal sealed class LibraryGroupingIndex
{
    private char[] _separators = [';', '/'];
    private readonly List<Track> _tracks = [];
    private readonly Dictionary<long, int> _indexById = [];
    private readonly Dictionary<string, int> _indexByPath =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<GroupIdentity, LibraryCardViewModel> _cards =
        new(GroupIdentityComparer.Instance);
    private IComparer<int>? _albumOrder;
    private IComparer<int>? _artistOrder;
    private IComparer<int>? _genreOrder;
    private IComparer<int>? _folderOrder;

    public IReadOnlyList<Track> Tracks => _tracks;

    public void ConfigureSeparators(string? separators)
    {
        var configured = (separators ?? ";/")
            .Where(character => character is ';' or '/' or '|' or ',')
            .Distinct()
            .ToArray();
        _separators = configured.Length == 0 ? [';', '/'] : configured;
    }

    public LibraryGroupSnapshot Reset(IReadOnlyList<Track> tracks)
    {
        _tracks.Clear();
        _tracks.AddRange(tracks);
        RebuildTrackLookups();
        _cards.Clear();
        // The kind is known at every insertion; keep separate maps so the full
        // rebuild hashes just the case-insensitive group key once, not (kind, key).
        var albums = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        var artists = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        var genres = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        var folderGroups = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        var names = new MembershipNames(_separators);
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase).GetAlternateLookup<ReadOnlySpan<char>>();
        for (var index = 0; index < _tracks.Count; index++)
        {
            var track = _tracks[index];
            if (track.IsMissing) continue;
            Add(albums, names.Album(track), index);
            foreach (var artist in names.Artists(track.DisplayArtist))
                Add(artists, artist, index);
            foreach (var genre in names.Genres(track.Genre))
                Add(genres, genre, index);
            var directory = GetDirectoryKey(track.Path);
            if (!folders.TryGetValue(directory, out var folder))
            {
                folder = new string(directory);
                folders.Set.Add(folder);
            }
            Add(folderGroups, folder, index);
        }

        Build("Album", albums);
        Build("Artist", artists);
        Build("Genre", genres);
        Build("Folder", folderGroups);

        return Snapshot();

        void Build(string kind, Dictionary<string, List<int>> groups)
        {
            foreach (var (key, indexes) in groups)
            {
                var identity = new GroupIdentity(kind, key);
                _cards[identity] = BuildCard(identity, indexes.ToArray());
            }
        }

        static void Add(Dictionary<string, List<int>> groups, string key, int index)
        {
            ref var indexes = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(groups, key, out _);
            if (indexes is null) indexes = [index];
            else if (indexes[^1] != index) indexes.Add(index);
        }
    }

    public LibraryGroupingUpdate Apply(
        IReadOnlyList<LibraryTrackUpdate> updates)
    {
        var affected = new Dictionary<GroupIdentity, HashSet<int>>(
            GroupIdentityComparer.Instance);
        var folderTreeChanged = false;

        foreach (var update in updates)
        {
            var index = FindTrackIndex(update);
            if (update.Track is null) continue;
            if (index >= 0)
            {
                var oldTrack = _tracks[index];
                folderTreeChanged |= oldTrack.IsMissing != update.Track.IsMissing
                    || (!oldTrack.IsMissing && !update.Track.IsMissing
                        && (!string.Equals(oldTrack.Path, update.Track.Path, StringComparison.Ordinal)
                            || !string.Equals(oldTrack.ArtworkPath, update.Track.ArtworkPath, StringComparison.Ordinal)));
                foreach (var identity in Memberships(oldTrack, _separators))
                {
                    UpdateMembers(identity).Remove(index);
                }
                if (oldTrack.Id > 0) _indexById.Remove(oldTrack.Id);
                _indexByPath.Remove(oldTrack.Path);
                _tracks[index] = update.Track;
            }
            else
            {
                folderTreeChanged |= !update.Track.IsMissing;
                index = _tracks.Count;
                _tracks.Add(update.Track);
            }

            foreach (var identity in Memberships(update.Track, _separators))
            {
                UpdateMembers(identity).Add(index);
            }
            if (update.Track.Id > 0)
                _indexById[update.Track.Id] = index;
            _indexByPath[update.Track.Path] = index;
        }

        var mutations = new List<LibraryGroupMutation>(affected.Count);
        foreach (var (identity, members) in affected)
        {
            _cards.TryGetValue(identity, out var previous);
            var replacement = members.Count == 0 ? null : BuildCard(identity, members.ToArray());
            if (replacement is null) _cards.Remove(identity);
            else _cards[identity] = replacement;
            mutations.Add(new LibraryGroupMutation(
                identity.Kind,
                identity.Key,
                previous,
                replacement));
        }

        return new LibraryGroupingUpdate(
            _tracks.ToArray(),
            mutations,
            affected.Keys.Select(identity => identity.Kind)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            folderTreeChanged);

        HashSet<int> UpdateMembers(GroupIdentity identity)
        {
            if (affected.TryGetValue(identity, out var members)) return members;
            members = _cards.TryGetValue(identity, out var card) ? new(card.TrackIndexes) : [];
            affected.Add(identity, members);
            return members;
        }
    }

    public LibraryGroupSnapshot Snapshot() => new(
        Cards("Album"),
        Cards("Artist"),
        Cards("Genre"),
        Cards("Folder"));

    private IReadOnlyList<LibraryCardViewModel> Cards(string kind) =>
        _cards
            .Where(pair => pair.Key.Kind.Equals(
                kind,
                StringComparison.OrdinalIgnoreCase))
            .Select(pair => pair.Value)
            .OrderBy(card => card.Title, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(card => card.Key, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private int FindTrackIndex(LibraryTrackUpdate update)
    {
        if (update.Track is { Id: > 0 } track
            && _indexById.TryGetValue(track.Id, out var byId))
            return byId;
        if (!string.IsNullOrWhiteSpace(update.Change.PreviousPath)
            && _indexByPath.TryGetValue(
                update.Change.PreviousPath,
                out var byPreviousPath))
            return byPreviousPath;
        return _indexByPath.TryGetValue(update.Change.Path, out var byPath)
            ? byPath
            : -1;
    }

    private void RebuildTrackLookups()
    {
        _indexById.Clear();
        _indexByPath.Clear();
        _indexById.EnsureCapacity(_tracks.Count);
        _indexByPath.EnsureCapacity(_tracks.Count);
        for (var index = 0; index < _tracks.Count; index++)
        {
            var track = _tracks[index];
            if (track.Id > 0) _indexById[track.Id] = index;
            _indexByPath[track.Path] = index;
        }
    }

    private LibraryCardViewModel BuildCard(GroupIdentity identity, int[] members) =>
        identity.Kind switch
        {
            "Album" => BuildAlbum(identity, members),
            "Artist" => BuildArtist(identity, members),
            "Genre" => BuildGenre(identity, members),
            "Folder" => BuildFolder(identity, members),
            _ => throw new ArgumentOutOfRangeException(nameof(identity))
        };

    private LibraryCardViewModel BuildAlbum(
        GroupIdentity identity,
        int[] members)
    {
        var first = _tracks[members.Min()];
        var artist = AlbumArtist(first);
        EnsureSorted(members, _albumOrder ??= Comparer<int>.Create(CompareAlbumMembers));
        var year = _tracks[members[0]].Year;
        foreach (var member in members)
            year = Math.Max(year, _tracks[member].Year);
        return Card(
            identity,
            first.DisplayAlbum,
            string.IsNullOrWhiteSpace(first.ReleaseType)
                ? year > 0 ? $"{artist} · {year}" : artist
                : year > 0 ? $"{artist} · {year} · {first.ReleaseType}" : $"{artist} · {first.ReleaseType}",
            members);
    }

    private LibraryCardViewModel BuildArtist(
        GroupIdentity identity,
        int[] members)
    {
        var albumCount = members
            .Select(index => _tracks[index].DisplayAlbum)
            .Distinct(StringComparer.CurrentCultureIgnoreCase)
            .Count();
        Array.Sort(members, _artistOrder ??= Comparer<int>.Create(CompareArtistMembers));
        return Card(
            identity,
            identity.Key,
            albumCount == 1 ? "1 album" : $"{albumCount:N0} albums",
            members);
    }

    private LibraryCardViewModel BuildGenre(
        GroupIdentity identity,
        int[] members)
    {
        Array.Sort(members, _genreOrder ??= Comparer<int>.Create(CompareGenreMembers));
        return Card(identity, identity.Key, "Genre", members);
    }

    private LibraryCardViewModel BuildFolder(
        GroupIdentity identity,
        int[] members)
    {
        var name = Path.GetFileName(
            identity.Key.TrimEnd(Path.DirectorySeparatorChar));
        EnsureSorted(members, _folderOrder ??= Comparer<int>.Create(CompareFolderMembers));
        return Card(
            identity,
            string.IsNullOrWhiteSpace(name) ? identity.Key : name,
            identity.Key,
            members,
            identity.Key);
    }

    // Browse queries already return many groups in their exact display order.
    // Watcher batches, locale collation and custom metadata need not: never
    // assume SQL order matches the view's comparer or its stable slot tie-break.
    private static void EnsureSorted(int[] members, IComparer<int> comparer)
    {
        for (var i = 1; i < members.Length; i++)
        {
            if (comparer.Compare(members[i - 1], members[i]) <= 0) continue;
            Array.Sort(members, comparer);
            return;
        }
    }

    private int CompareAlbumMembers(int left, int right)
    {
        var x = _tracks[left];
        var y = _tracks[right];
        var order = x.DiscNumber.CompareTo(y.DiscNumber);
        if (order == 0) order = x.TrackNumber.CompareTo(y.TrackNumber);
        if (order == 0) order = string.Compare(x.Title, y.Title, StringComparison.CurrentCulture);
        return order != 0 ? order : left.CompareTo(right);
    }

    private int CompareArtistMembers(int left, int right)
    {
        var x = _tracks[left];
        var y = _tracks[right];
        var order = x.Year.CompareTo(y.Year);
        if (order == 0) order = string.Compare(x.Album, y.Album, StringComparison.CurrentCulture);
        if (order == 0) order = x.TrackNumber.CompareTo(y.TrackNumber);
        return order != 0 ? order : left.CompareTo(right);
    }

    private int CompareGenreMembers(int left, int right)
    {
        var x = _tracks[left];
        var y = _tracks[right];
        var order = string.Compare(x.Artist, y.Artist, StringComparison.CurrentCulture);
        if (order == 0) order = string.Compare(x.Album, y.Album, StringComparison.CurrentCulture);
        if (order == 0) order = x.TrackNumber.CompareTo(y.TrackNumber);
        return order != 0 ? order : left.CompareTo(right);
    }

    private int CompareFolderMembers(int left, int right)
    {
        var order = StringComparer.OrdinalIgnoreCase.Compare(_tracks[left].Path, _tracks[right].Path);
        return order != 0 ? order : left.CompareTo(right);
    }

    private LibraryCardViewModel Card(
        GroupIdentity identity,
        string title,
        string subtitle,
        IReadOnlyList<int> indexes,
        string detail = "")
    {
        var representative = indexes.Count > 0
            ? _tracks[indexes[0]]
            : null;
        return new LibraryCardViewModel
        {
            Kind = identity.Kind,
            Key = identity.Key,
            Title = title,
            Subtitle = subtitle,
            Detail = detail,
            TrackIndexes = indexes,
            TrackCount = indexes.Count,
            RepresentativeTrack = representative,
            ArtworkPath = string.IsNullOrWhiteSpace(
                representative?.ArtworkPath)
                ? null
                : representative.ArtworkPath
        };
    }

    private static IEnumerable<GroupIdentity> Memberships(Track track, char[] separators)
    {
        if (track.IsMissing) yield break;

        yield return new GroupIdentity(
            "Album",
            AlbumKey(AlbumArtist(track), track.DisplayAlbum, track.ReleaseType));

        foreach (var artist in SplitValues(track.DisplayArtist, separators))
            yield return new GroupIdentity("Artist", artist);
        foreach (var genre in SplitValues(track.Genre, separators, "Uncategorized"))
            yield return new GroupIdentity("Genre", genre);
        yield return new GroupIdentity(
            "Folder",
            Path.GetDirectoryName(track.Path) ?? track.Path);
    }

    private static ReadOnlySpan<char> GetDirectoryKey(string path)
    {
        var directory = Path.GetDirectoryName(path.AsSpan());
        // The string overload also normalizes noncanonical Windows separators.
        if (directory.IsEmpty || directory.Contains('/') || directory[1..].IndexOf(@"\\".AsSpan(), StringComparison.Ordinal) >= 0)
            return Path.GetDirectoryName(path) ?? path;
        return directory;
    }

    private static string AlbumArtist(Track track) => track.IsCompilation ? "Various Artists"
        : string.IsNullOrWhiteSpace(track.AlbumArtist) ? track.DisplayArtist : track.AlbumArtist;

    private static string AlbumKey(string artist, string album, string releaseType) => $"{artist}\0{album}\0{releaseType}";

    private static string[] SplitValues(
        string? value,
        char[] separators,
        string fallback = "Unknown artist")
    {
        if (string.IsNullOrWhiteSpace(value)) return [fallback];
        var values = value
            .Split(
                separators,
                StringSplitOptions.RemoveEmptyEntries
                | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
        return values.Length == 0 ? [fallback] : values;
    }

    private sealed class MembershipNames(char[] separators)
    {
        private const int CacheLimit = 4096;
        private readonly Dictionary<(string Artist, string Album, string Release), string> _albums = [];
        private readonly Dictionary<string, string[]> _artists = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string[]> _genres = new(StringComparer.Ordinal);

        public string Album(Track track)
        {
            var key = (AlbumArtist(track), track.DisplayAlbum, track.ReleaseType);
            if (_albums.TryGetValue(key, out var cached)) return cached;
            var result = AlbumKey(key.Item1, key.Item2, key.Item3);
            if (_albums.Count < CacheLimit) _albums.Add(key, result);
            return result;
        }

        public string[] Artists(string value) => Split(value, _artists, "Unknown artist");
        public string[] Genres(string value) => Split(value, _genres, "Uncategorized");

        private string[] Split(string value, Dictionary<string, string[]> cache, string fallback)
        {
            if (cache.TryGetValue(value, out var cached)) return cached;
            var result = SplitValues(value, separators, fallback);
            if (cache.Count < CacheLimit) cache.Add(value, result);
            return result;
        }
    }

    private readonly record struct GroupIdentity(string Kind, string Key);

    private sealed class GroupIdentityComparer :
        IEqualityComparer<GroupIdentity>
    {
        public static GroupIdentityComparer Instance { get; } = new();

        public bool Equals(GroupIdentity x, GroupIdentity y) =>
            string.Equals(x.Kind, y.Kind, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.Key, y.Key, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode(GroupIdentity obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Kind),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Key));
    }
}

internal sealed record LibraryTrackUpdate(
    LibraryFileChange Change,
    Track? Track);

internal sealed record LibraryGroupMutation(
    string Kind,
    string Key,
    LibraryCardViewModel? Previous,
    LibraryCardViewModel? Replacement);

internal sealed record LibraryGroupingUpdate(
    IReadOnlyList<Track> Tracks,
    IReadOnlyList<LibraryGroupMutation> Mutations,
    IReadOnlyList<string> AffectedKinds,
    bool FolderTreeChanged);

internal sealed record LibraryGroupSnapshot(
    IReadOnlyList<LibraryCardViewModel> Albums,
    IReadOnlyList<LibraryCardViewModel> Artists,
    IReadOnlyList<LibraryCardViewModel> Genres,
    IReadOnlyList<LibraryCardViewModel> Folders);
