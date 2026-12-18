using System.Net;
using System.Text;
using System.Text.Json;

namespace Dextromethorphan.Infrastructure.Library;

/// <summary>Only a tagged release title and its credited artist. Never a path or track title.</summary>
public sealed record PublicAlbumKey
{
    private const int TagLimit = 160;

    private PublicAlbumKey(string artist, string album) => (Artist, Album) = (artist, album);

    public string Artist { get; }
    public string Album { get; }

    public static PublicAlbumKey? FromTags(string? album, string? albumArtist, string? trackArtist)
    {
        var artist = CleanTag(string.IsNullOrWhiteSpace(albumArtist) ? trackArtist : albumArtist);
        var title = CleanTag(album);
        return artist is not null && title is not null ? new(artist, title) : null;
    }

    internal static string? CleanTag(string? value)
    {
        if (value is null || value.Length > TagLimit || value.Any(char.IsControl)) return null;
        value = value.Trim();
        if (value.Length == 0 || value.Equals("Unknown artist", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("Unknown album", StringComparison.OrdinalIgnoreCase) || value.Equals("Unknown", StringComparison.OrdinalIgnoreCase) ||
            value is "." or ".." || value.Contains('\\') || value.StartsWith('/') || value.StartsWith("./", StringComparison.Ordinal) ||
            value.StartsWith("../", StringComparison.Ordinal) || value.StartsWith("~/", StringComparison.Ordinal) ||
            value.Contains("://", StringComparison.Ordinal) || value.Contains("/../", StringComparison.Ordinal) ||
            value.StartsWith("file:", StringComparison.OrdinalIgnoreCase) || value.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ||
            (value.Length > 1 && char.IsAsciiLetter(value[0]) && value[1] == ':')) return null;
        try { return value.Normalize(NormalizationForm.FormC); }
        catch (ArgumentException) { return null; }
    }
}

/// <summary>An allow-listed Cover Art Archive image, never an arbitrary request URL.</summary>
public sealed record PublicAlbumCover
{
    private PublicAlbumCover(Uri imageUrl) => ImageUrl = imageUrl;

    public Uri ImageUrl { get; }

    public static PublicAlbumCover? FromArchiveRedirect(Uri? location)
    {
        if (location is not { IsAbsoluteUri: true, IsDefaultPort: true, Scheme: "https", Host: "archive.org" } ||
            location.UserInfo.Length != 0 || location.Query.Length != 0 || location.Fragment.Length != 0) return null;
        var segments = location.AbsolutePath.Split('/');
        if (segments is not ["", "download", var directory, var file] ||
            !directory.StartsWith("mbid-", StringComparison.Ordinal) ||
            !Guid.TryParseExact(directory.AsSpan(5), "D", out var release) || release == Guid.Empty ||
            !file.StartsWith(directory + "-", StringComparison.Ordinal)) return null;

        // The current CAA server uses _thumb500.jpg; also accept its legacy 500px thumbnail spelling.
        var suffix = file.EndsWith("_thumb500.jpg", StringComparison.Ordinal) ? "_thumb500.jpg" : "-500.jpg";
        if (!file.EndsWith(suffix, StringComparison.Ordinal)) return null;
        var length = file.Length - directory.Length - 1 - suffix.Length;
        if (length is < 1 or > 20) return null;
        var id = file.Substring(directory.Length + 1, length);
        if (!id.All(char.IsAsciiDigit)) return null;
        var bucket = $"mbid-{release:D}";
        return new(new Uri($"https://archive.org/download/{bucket}/{bucket}-{id}{suffix}"));
    }
}

/// <summary>Optional read-only public cover matching. Holds at most 128 short-lived entries in memory only.</summary>
public sealed class PublicAlbumCoverLookup
{
    private const int MatchLimit = 20;
    private const int JsonLimit = 256 * 1024;
    private const int CacheLimit = 128;
    private static readonly Lazy<HttpClient> Client = new(() => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(4),
        MaxResponseHeadersLength = 16
    }));
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<PublicAlbumKey, CacheEntry> _cache = [];
    private readonly HttpClient? _testClient;
    private readonly TimeProvider _clock;
    private readonly Func<HttpClient, HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _send;
    private DateTimeOffset _cooldownUntil;

    public PublicAlbumCoverLookup() : this(null, TimeProvider.System, MetadataMatchService.SendPacedAsync) { }

    internal PublicAlbumCoverLookup(HttpClient? client, TimeProvider clock,
        Func<HttpClient, HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) =>
        (_testClient, _clock, _send) = (client, clock, send);

    public async Task<PublicAlbumCover?> FindAsync(PublicAlbumKey key, CancellationToken cancellation)
    {
        await _gate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            cancellation.ThrowIfCancellationRequested();
            var now = _clock.GetUtcNow();
            if (_cache.TryGetValue(key, out var entry) && entry.Expires > now) return entry.Cover;
            if (_cooldownUntil > now) return null;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            (PublicAlbumCover? Cover, TimeSpan Ttl) result;
            try { result = await FindCoreAsync(key, timeout.Token).ConfigureAwait(false); }
            catch (Exception e) when (e is HttpRequestException or IOException or JsonException or OperationCanceledException)
            {
                cancellation.ThrowIfCancellationRequested();
                result = (null, TimeSpan.FromSeconds(60));
            }
            cancellation.ThrowIfCancellationRequested();
            if (_cache.Count >= CacheLimit && !_cache.ContainsKey(key))
                _cache.Remove(_cache.MinBy(item => item.Value.Expires).Key);
            _cache[key] = new(result.Cover, _clock.GetUtcNow() + result.Ttl);
            return result.Cover;
        }
        finally { _gate.Release(); }
    }

    private async Task<(PublicAlbumCover? Cover, TimeSpan Ttl)> FindCoreAsync(PublicAlbumKey key, CancellationToken cancellation)
    {
        Guid? group, exactEdition;
        bool canTryGroup;
        // Prefer the title on an official edition. The release group may have a
        // different title from the one printed on a localized edition.
        using (var data = await SearchAsync("release", "release", key, cancellation).ConfigureAwait(false))
        {
            if (!data.IsSuccessStatusCode) return Miss(data);
            using var json = await ReadSearchAsync(data, cancellation).ConfigureAwait(false);
            (group, exactEdition, canTryGroup) = MatchOfficialRelease(json.RootElement, key);
        }
        if (group is null && canTryGroup)
        {
            using var data = await SearchAsync("release-group", "releasegroup", key, cancellation).ConfigureAwait(false);
            if (!data.IsSuccessStatusCode) return Miss(data);
            using var json = await ReadSearchAsync(data, cancellation).ConfigureAwait(false);
            group = MatchReleaseGroup(json.RootElement, key);
        }

        if (group is null) return (null, TimeSpan.FromHours(2));
        if (exactEdition is { } edition)
        {
            var direct = await CheckFrontAsync("release", edition, cancellation).ConfigureAwait(false);
            if (direct.Cover is not null || !direct.NotFound) return (direct.Cover, direct.Ttl);
        }
        var grouped = await CheckFrontAsync("release-group", group.Value, cancellation).ConfigureAwait(false);
        return (grouped.Cover, grouped.Ttl);
    }

    private async Task<HttpResponseMessage> SearchAsync(string endpoint, string field, PublicAlbumKey key, CancellationToken cancellation)
    {
        // Slash must be escaped for the search parser even inside a phrase.
        static string Quote(string value) => "\"" + value.Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("/", "\\/", StringComparison.Ordinal) + "\"";
        var credit = key.Artist.Equals("Various Artists", StringComparison.OrdinalIgnoreCase)
            ? "arid:89ad4ac3-39f7-470e-963a-56509c546377" // MusicBrainz's official Various Artists credit
            : $"artist:{Quote(key.Artist)}";
        var query = $"{field}:{Quote(key.Album)} AND {credit}";
        using var request = Request(HttpMethod.Get, $"https://musicbrainz.org/ws/2/{endpoint}/?query=" +
            Uri.EscapeDataString(query) + $"&fmt=json&limit={MatchLimit.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
        request.Headers.Accept.ParseAdd("application/json");
        return await _send(_testClient ?? Client.Value, request, cancellation).ConfigureAwait(false);
    }

    private static async Task<JsonDocument> ReadSearchAsync(HttpResponseMessage response, CancellationToken cancellation)
    {
        await response.Content.LoadIntoBufferAsync(JsonLimit, cancellation).ConfigureAwait(false);
        using var stream = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, new() { MaxDepth = 20 }, cancellation).ConfigureAwait(false);
    }

    private async Task<(PublicAlbumCover? Cover, TimeSpan Ttl, bool NotFound)> CheckFrontAsync(string kind, Guid id, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        // HEAD verifies an expected redirect without downloading image bytes.
        using var verify = Request(HttpMethod.Head, $"https://coverartarchive.org/{kind}/{id:D}/front-500");
        using var response = await _send(_testClient ?? Client.Value, verify, cancellation).ConfigureAwait(false);
        var cover = response.StatusCode == HttpStatusCode.TemporaryRedirect
            ? PublicAlbumCover.FromArchiveRedirect(response.Headers.Location) : null;
        if (cover is not null) return (cover, TimeSpan.FromHours(24), false);
        var miss = Miss(response);
        return (miss.Cover, miss.Ttl, response.StatusCode == HttpStatusCode.NotFound);
    }

    private (PublicAlbumCover? Cover, TimeSpan Ttl) Miss(HttpResponseMessage response)
    {
        if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
        {
            var now = _clock.GetUtcNow();
            var retry = response.Headers.RetryAfter;
            var seconds = (retry?.Delta ?? (retry?.Date - now) ?? TimeSpan.FromSeconds(60)).TotalSeconds;
            // Honor provider Retry-After rather than retry during the current track.
            _cooldownUntil = now + TimeSpan.FromSeconds(Math.Clamp(seconds, 10, 86_400));
        }
        return (null, response.StatusCode == HttpStatusCode.NotFound ? TimeSpan.FromHours(2) : TimeSpan.FromSeconds(60));
    }

    private static HttpRequestMessage Request(HttpMethod method, string url)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.UserAgent.ParseAdd("Dextromethorphan/0.1 (+https://github.com/moonnomi/Dextromethorphan)");
        return request;
    }

    private static Guid? MatchReleaseGroup(JsonElement data, PublicAlbumKey key)
    {
        if (!TryCompleteResults(data, "release-groups", out var groups))
            return null;
        Guid? match = null;
        foreach (var group in groups.EnumerateArray())
        {
            if (!MatchesTitleAndCredit(group, key)) continue;
            if (Id(group) is not { } id || (match is not null && match != id))
                return null;
            match = id;
        }
        return match;
    }

    private static (Guid? Group, Guid? ExactEdition, bool CanTryGroup) MatchOfficialRelease(JsonElement data, PublicAlbumKey key)
    {
        if (!TryCompleteResults(data, "releases", out var releases))
            return (null, null, false);
        Guid? group = null, edition = null;
        var multipleEditions = false;
        foreach (var release in releases.EnumerateArray())
        {
            // Ignore pseudo-releases. They often represent alternate tracklists and
            // are not evidence that an exact, official publication exists.
            if (!string.Equals(Text(release, "status"), "Official", StringComparison.OrdinalIgnoreCase) ||
                !MatchesTitleAndCredit(release, key)) continue;
            if (Id(release) is not { } releaseId ||
                !release.TryGetProperty("release-group", out var groupItem) ||
                Id(groupItem) is not { } groupId || (group is not null && group != groupId))
                return (null, null, false);
            group = groupId;
            multipleEditions |= edition is not null && edition != releaseId;
            edition = releaseId;
        }
        return (group, multipleEditions ? null : edition, group is null);
    }

    private static bool TryCompleteResults(JsonElement data, string field, out JsonElement results)
    {
        results = default;
        return data.ValueKind == JsonValueKind.Object &&
            data.TryGetProperty(field, out results) && results.ValueKind == JsonValueKind.Array &&
            data.TryGetProperty("count", out var total) && total.ValueKind == JsonValueKind.Number &&
            total.TryGetInt32(out var count) && count == results.GetArrayLength() && count <= MatchLimit;
    }

    private static Guid? Id(JsonElement data) =>
        Guid.TryParseExact(Text(data, "id"), "D", out var id) && id != Guid.Empty ? id : null;

    private static bool MatchesTitleAndCredit(JsonElement item, PublicAlbumKey key)
    {
        if (!Exact(Text(item, "title"), key.Album) ||
            !item.TryGetProperty("artist-credit", out var credits) || credits.ValueKind != JsonValueKind.Array)
            return false;
        var credited = new StringBuilder();
        foreach (var person in credits.EnumerateArray())
        {
            var name = Text(person, "name");
            if (string.IsNullOrWhiteSpace(name)) return false;
            credited.Append(name).Append(Text(person, "joinphrase"));
            if (credited.Length > 160) return false;
        }
        return Exact(credited.ToString(), key.Artist);
    }

    private static bool Exact(string? left, string right) =>
        string.Equals(PublicAlbumKey.CleanTag(left), right, StringComparison.OrdinalIgnoreCase);

    private static string? Text(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private readonly record struct CacheEntry(PublicAlbumCover? Cover, DateTimeOffset Expires);
}
