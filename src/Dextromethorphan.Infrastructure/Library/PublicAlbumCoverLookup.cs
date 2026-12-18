using System.Net;
using System.Text;
using System.Text.Json;
using Dextromethorphan.Infrastructure.Storage;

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

/// <summary>Optional read-only public cover matching with a bounded persistent result cache.</summary>
public sealed class PublicAlbumCoverLookup
{
    private const int MatchLimit = 20;
    private const int JsonLimit = 256 * 1024;
    private const int TransientLimit = 128;
    private static readonly TimeSpan TryAgainSoon = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan InconclusiveTtl = TimeSpan.FromHours(2);
    private static readonly Lazy<HttpClient> Client = new(() => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(4),
        MaxResponseHeadersLength = 16
    }));
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, DateTimeOffset> _transient = new(StringComparer.Ordinal);
    private readonly PublicAlbumCoverCache _cache;
    private readonly HttpClient? _testClient;
    private readonly TimeProvider _clock;
    private readonly Func<HttpClient, HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _send;
    private DateTimeOffset _cooldownUntil;

    public PublicAlbumCoverLookup() : this(null, TimeProvider.System, MetadataMatchService.SendPacedAsync, new AppPaths()) { }

    internal PublicAlbumCoverLookup(HttpClient? client, TimeProvider clock,
        Func<HttpClient, HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send, AppPaths? paths = null)
    {
        (_testClient, _clock, _send) = (client, clock, send);
        _cache = new PublicAlbumCoverCache(paths, clock);
    }

    public async Task<PublicAlbumCover?> FindAsync(PublicAlbumKey key, CancellationToken cancellation)
    {
        await _gate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            cancellation.ThrowIfCancellationRequested();
            var digest = PublicAlbumCoverCache.KeyFor(key);
            var cached = await _cache.ReadAsync(digest, cancellation).ConfigureAwait(false);
            if (cached.Hit) return cached.Cover;

            var now = _clock.GetUtcNow();
            if ((_transient.TryGetValue(digest, out var expires) && expires > now) || _cooldownUntil > now)
                return null;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            LookupResult result;
            try { result = await FindCoreAsync(key, timeout.Token).ConfigureAwait(false); }
            catch (Exception e) when (e is HttpRequestException or IOException or JsonException or OperationCanceledException)
            {
                cancellation.ThrowIfCancellationRequested();
                result = LookupResult.Transient(TryAgainSoon);
            }
            cancellation.ThrowIfCancellationRequested();
            if (result.Cover is not null || result.ConfirmedMiss)
            {
                _transient.Remove(digest);
                await _cache.RememberAsync(digest, result.Cover, cancellation).ConfigureAwait(false);
            }
            else
            {
                _transient[digest] = _clock.GetUtcNow() + result.RetryDelay;
                if (_transient.Count > TransientLimit)
                    _transient.Remove(_transient.MinBy(item => item.Value).Key);
            }
            return result.Cover;
        }
        finally { _gate.Release(); }
    }

    private async Task<LookupResult> FindCoreAsync(PublicAlbumKey key, CancellationToken cancellation)
    {
        CatalogMatch match;
        // Prefer the title on an official edition. The release group may have a
        // different title from the one printed on a localized edition.
        using (var data = await SearchAsync("release", "release", key, cancellation).ConfigureAwait(false))
        {
            if (data.StatusCode != HttpStatusCode.OK) return Miss(data);
            using var json = await ReadSearchAsync(data, cancellation).ConfigureAwait(false);
            match = MatchCatalog(json.RootElement, key, officialRelease: true);
        }
        if (match.State == CatalogState.NoMatch)
        {
            using var data = await SearchAsync("release-group", "releasegroup", key, cancellation).ConfigureAwait(false);
            if (data.StatusCode != HttpStatusCode.OK) return Miss(data);
            using var json = await ReadSearchAsync(data, cancellation).ConfigureAwait(false);
            match = MatchCatalog(json.RootElement, key, officialRelease: false);
        }

        if (match.State == CatalogState.NoMatch) return LookupResult.NotFound;
        if (match.Group is not { } group) return LookupResult.Transient(InconclusiveTtl);

        if (match.Edition is { } edition)
        {
            var direct = await CheckFrontAsync("release", edition, cancellation).ConfigureAwait(false);
            if (!direct.ConfirmedMiss) return direct;
        }
        return await CheckFrontAsync("release-group", group, cancellation).ConfigureAwait(false);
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

    private async Task<LookupResult> CheckFrontAsync(string kind, Guid id, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        // HEAD verifies an expected redirect without downloading image bytes.
        using var verify = Request(HttpMethod.Head, $"https://coverartarchive.org/{kind}/{id:D}/front-500");
        using var response = await _send(_testClient ?? Client.Value, verify, cancellation).ConfigureAwait(false);
        var cover = response.StatusCode == HttpStatusCode.TemporaryRedirect
            ? PublicAlbumCover.FromArchiveRedirect(response.Headers.Location) : null;
        if (cover is not null) return new(cover, false, TimeSpan.Zero);
        return response.StatusCode == HttpStatusCode.NotFound ? LookupResult.NotFound : Miss(response);
    }

    private LookupResult Miss(HttpResponseMessage response)
    {
        if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
        {
            var now = _clock.GetUtcNow();
            var retry = response.Headers.RetryAfter;
            var seconds = (retry?.Delta ?? (retry?.Date - now) ?? TimeSpan.FromSeconds(60)).TotalSeconds;
            // Honor provider Retry-After rather than retry during the current track.
            _cooldownUntil = now + TimeSpan.FromSeconds(Math.Clamp(seconds, 10, 86_400));
        }
        return LookupResult.Transient(response.StatusCode == HttpStatusCode.NotFound ? InconclusiveTtl : TryAgainSoon);
    }

    private static HttpRequestMessage Request(HttpMethod method, string url)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.UserAgent.ParseAdd("Dextromethorphan/0.1 (+https://github.com/moonnomi/Dextromethorphan)");
        return request;
    }

    private static CatalogMatch MatchCatalog(JsonElement data, PublicAlbumKey key, bool officialRelease)
    {
        if (!TryCompleteResults(data, officialRelease ? "releases" : "release-groups", out var results))
            return new(CatalogState.Invalid);

        Guid? group = null, edition = null;
        var multipleEditions = false;
        var ambiguous = false;
        foreach (var item in results.EnumerateArray())
        {
            if (Id(item) is not { } id || !TryMatchFields(item, key, out var exact))
                return new(CatalogState.Invalid);
            if (!exact) continue;

            var groupId = id;
            if (officialRelease)
            {
                var status = Text(item, "status");
                if (string.IsNullOrWhiteSpace(status)) return new(CatalogState.Invalid);
                // Pseudo-releases are not evidence of a matching official edition.
                if (!status.Equals("Official", StringComparison.OrdinalIgnoreCase)) continue;
                if (!item.TryGetProperty("release-group", out var groupItem) || Id(groupItem) is not { } officialGroup)
                    return new(CatalogState.Invalid);
                groupId = officialGroup;
                multipleEditions |= edition is not null && edition != id;
                edition = id;
            }
            ambiguous |= group is not null && group != groupId;
            group = groupId;
        }

        if (ambiguous) return new(CatalogState.Ambiguous);
        return group is null
            ? new(CatalogState.NoMatch)
            : new(CatalogState.Match, group, multipleEditions ? null : edition);
    }

    private static bool TryCompleteResults(JsonElement data, string field, out JsonElement results)
    {
        results = default;
        return data.ValueKind == JsonValueKind.Object &&
            data.TryGetProperty(field, out results) && results.ValueKind == JsonValueKind.Array &&
            data.TryGetProperty("count", out var total) && total.ValueKind == JsonValueKind.Number &&
            total.TryGetInt32(out var count) && count == results.GetArrayLength() && count <= MatchLimit &&
            (!data.TryGetProperty("offset", out var offset) ||
                (offset.ValueKind == JsonValueKind.Number && offset.TryGetInt32(out var start) && start == 0));
    }

    private static Guid? Id(JsonElement data) =>
        Guid.TryParseExact(Text(data, "id"), "D", out var id) && id != Guid.Empty ? id : null;

    private static bool TryMatchFields(JsonElement item, PublicAlbumKey key, out bool exact)
    {
        exact = false;
        var title = Text(item, "title");
        if (string.IsNullOrWhiteSpace(title) ||
            !item.TryGetProperty("artist-credit", out var credits) || credits.ValueKind != JsonValueKind.Array ||
            credits.GetArrayLength() == 0)
            return false;
        var credited = new StringBuilder();
        var oversized = false;
        foreach (var person in credits.EnumerateArray())
        {
            var name = Text(person, "name");
            if (string.IsNullOrWhiteSpace(name)) return false;
            if (person.TryGetProperty("joinphrase", out var join) && join.ValueKind != JsonValueKind.String)
                return false;
            var phrase = Text(person, "joinphrase");
            // The input tag limit is shorter than some valid catalog credits.
            // Such a row cannot be exact, but it must not hide a separate valid match.
            oversized |= name.Length + (phrase?.Length ?? 0) > 160 - credited.Length;
            if (!oversized) credited.Append(name).Append(phrase);
        }
        exact = !oversized && Exact(title, key.Album) && Exact(credited.ToString(), key.Artist);
        return true;
    }

    private static bool Exact(string? left, string right) =>
        string.Equals(PublicAlbumKey.CleanTag(left), right, StringComparison.OrdinalIgnoreCase);

    private static string? Text(JsonElement item, string name)
    {
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty(name, out var value)
            || value.ValueKind != JsonValueKind.String) return null;
        // JsonDocument may defer validating UTF-8 until a string is decoded.
        try { return value.GetString(); }
        catch (InvalidOperationException e) { throw new JsonException("Invalid UTF-8 in a public catalog field.", e); }
    }

    private enum CatalogState { Invalid, NoMatch, Ambiguous, Match }
    private readonly record struct CatalogMatch(CatalogState State, Guid? Group = null, Guid? Edition = null);
    private readonly record struct LookupResult(PublicAlbumCover? Cover, bool ConfirmedMiss, TimeSpan RetryDelay)
    {
        internal static LookupResult NotFound => new(null, true, TimeSpan.Zero);
        internal static LookupResult Transient(TimeSpan delay) => new(null, false, delay);
    }
}
