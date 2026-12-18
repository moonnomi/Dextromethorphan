using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Dextromethorphan.App.WindowsIntegration;
using Dextromethorphan.Core.Models;
using Dextromethorphan.Infrastructure.Library;
using Dextromethorphan.Infrastructure.Storage;

namespace Dextromethorphan.Tests;

public sealed class DiscordAlbumCoverTests
{
    private const string Group = "11111111-1111-1111-1111-111111111111";
    private const string Release = "22222222-2222-2222-2222-222222222222";
    internal const string FixtureUrl = $"https://archive.org/download/mbid-{Release}/mbid-{Release}-123456789_thumb500.jpg";
    private static readonly PublicAlbumKey Album = PublicAlbumKey.FromTags("Fixture \"Album\"", "Artist A & Artist B", "Not in the query")!;

    [Fact]
    public void CoverLookupIsSeparateFromAllOtherPresenceOptions()
    {
        Assert.False(new DiscordPresenceOptions().ShareArtwork);
        Assert.Null(PublicAlbumKey.FromTags("Unknown album", "Fixture artist", "Fallback artist"));
        Assert.Null(PublicAlbumKey.FromTags("Fixture album", @"C:\secret\artist", "Fallback artist"));
        Assert.Null(PublicAlbumKey.FromTags("Fixture album", "file:///tmp/private", null));
        Assert.Null(PublicAlbumKey.FromTags("../secret", null, "Fixture artist"));
        Assert.Null(PublicAlbumKey.FromTags("Fixture album", null, "Unknown artist"));
        Assert.Equal("AC/DC", PublicAlbumKey.FromTags("Fixture album", "", "AC/DC")!.Artist);
    }

    [Fact]
    public async Task CompilationLookupEscapesSlashAndUsesVariousArtistsId()
    {
        var key = PublicAlbumKey.FromTags("Split/Example", "Various Artists", "Not in the query")!;
        using var client = new HttpClient(new Handler((request, _) =>
        {
            if (request.Method == HttpMethod.Get)
            {
                var query = Uri.UnescapeDataString(request.RequestUri!.Query);
                Assert.Contains("release:\"Split\\/Example\" AND arid:89ad4ac3-39f7-470e-963a-56509c546377", query, StringComparison.Ordinal);
                Assert.DoesNotContain("Not in the query", query, StringComparison.Ordinal);
                return Json(new { count = 1, releases = new[] { new Dictionary<string, object> {
                    ["id"] = Release, ["title"] = key.Album, ["status"] = "Official",
                    ["release-group"] = new { id = Group },
                    ["artist-credit"] = new[] { new { name = key.Artist } }
                } } });
            }
            Assert.Equal($"/release/{Release}/front-500", request.RequestUri!.AbsolutePath);
            return Redirect(FixtureUrl);
        }));
        Assert.Equal(FixtureUrl, (await NewLookup(client).FindAsync(key, TestContext.Current.CancellationToken))?.ImageUrl.AbsoluteUri);
    }

    [Fact]
    public async Task FallbackWaitsForAnActualMissAndNeverReplacesAMatchingCover()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var ct = deadline.Token;
        var matches = Channel.CreateUnbounded<TaskCompletionSource<PublicAlbumCover?>>();
        var session = new FakeDiscord();
        var publisher = new DiscordPresencePublisher(_ => { }, (_, _) => Task.FromResult<IPresenceSession>(session), spacing: TimeSpan.Zero)
        {
            ResolveCoverAsync = (_, token) =>
            {
                var work = new TaskCompletionSource<PublicAlbumCover?>(TaskCreationOptions.RunContinuationsAsynchronously);
                matches.Writer.TryWrite(work);
                return work.Task.WaitAsync(token);
            }
        };
        var playing = new PresenceActivity("Track", "Metadata", 1, 10);
        var different = PublicAlbumKey.FromTags("Different", "Fixture artist", null)!;
        try
        {
            publisher.Set("123456789012345678", playing, coverKey: Album, useFallbackTile: true);
            Assert.Equal(playing, await session.Next(ct));
            var first = await matches.Reader.ReadAsync(ct);
            first.SetResult(null);
            Assert.Equal(playing with { UseFallbackTile = true }, await session.Next(ct));
            publisher.Set("123456789012345678", playing, coverKey: different, useFallbackTile: true);
            Assert.Equal(playing, await session.Next(ct));
            var second = await matches.Reader.ReadAsync(ct);
            var cover = PublicAlbumCover.FromArchiveRedirect(new Uri(FixtureUrl));
            second.SetResult(cover);
            Assert.Equal(playing with { Cover = cover }, await session.Next(ct));
        }
        finally { await publisher.StopAsync(); }
    }

    [Theory]
    [InlineData("https://example.test/cover.jpg")]
    [InlineData("http://archive.org/download/image.jpg")]
    [InlineData("file:///C:/cover.jpg")]
    [InlineData("https://archive.org.evil.test/download/image.jpg")]
    [InlineData("https://archive.org/download/local-profile/cover.jpg")]
    [InlineData(FixtureUrl + "?private=data")]
    [InlineData(FixtureUrl + "#private")]
    public void RejectsUntrustedImageTargets(string url) =>
        Assert.Null(PublicAlbumCover.FromArchiveRedirect(new Uri(url)));

    [Fact]
    public async Task SendsOnlyAlbumAndExactArtistToSearchThenChecksPublicFrontCoverWithoutDownloading()
    {
        using var client = new HttpClient(new Handler((request, _) =>
        {
            Assert.Null(request.Content);
            Assert.Null(request.Headers.Authorization);
            Assert.Contains("github.com/moonnomi/Dextromethorphan", request.Headers.UserAgent.ToString(), StringComparison.Ordinal);
            if (request.Method == HttpMethod.Get)
            {
                Assert.Equal("musicbrainz.org", request.RequestUri!.Host);
                if (request.RequestUri.AbsolutePath == "/ws/2/release/")
                    return Json(new { count = 0, releases = Array.Empty<object>() });
                Assert.Equal("/ws/2/release-group/", request.RequestUri.AbsolutePath);
                var query = Uri.UnescapeDataString(request.RequestUri.Query);
                Assert.Contains("releasegroup:\"Fixture \\\"Album\\\"\" AND artist:\"Artist A & Artist B\"", query, StringComparison.Ordinal);
                Assert.DoesNotContain("Not in the query", query, StringComparison.Ordinal);
                return Search((Release, Album.Album, "Artist A", " & ", new string('X', 170)),
                    (Group, Album.Album, "Artist A", " & ", "Artist B"));
            }
            Assert.Equal(HttpMethod.Head, request.Method);
            Assert.Equal($"https://coverartarchive.org/release-group/{Group}/front-500", request.RequestUri!.AbsoluteUri);
            return Redirect(FixtureUrl);
        }));
        var lookup = NewLookup(client);
        var ct = TestContext.Current.CancellationToken;
        Assert.Equal(FixtureUrl, (await lookup.FindAsync(Album, ct))?.ImageUrl.AbsoluteUri);
        Assert.Equal(FixtureUrl, (await lookup.FindAsync(Album, ct))?.ImageUrl.AbsoluteUri);
    }

    [Theory]
    [InlineData("translated")]
    [InlineData("no-edition-cover")]
    [InlineData("ambiguous")]
    [InlineData("wrong-artist")]
    [InlineData("pseudo-only")]
    public async Task ExactOfficialEditionCanResolveAReleaseGroupWithADifferentTitle(string scenario)
    {
        var calls = new List<string>();
        string anotherGroup = "33333333-3333-4333-8333-333333333333";
        object Edition(string id, string group, string status = "Official", string second = "Artist B") => new Dictionary<string, object>
        {
            ["id"] = id, ["title"] = Album.Album, ["status"] = status,
            ["release-group"] = new { id = group },
            ["artist-credit"] = new[] { new { name = "Artist A", joinphrase = " & " }, new { name = second, joinphrase = "" } }
        };
        using var client = new HttpClient(new Handler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            calls.Add(path);
            if (path == "/ws/2/release-group/") return Search();
            if (path == "/ws/2/release/")
            {
                Assert.Contains("release:\"Fixture", Uri.UnescapeDataString(request.RequestUri.Query), StringComparison.Ordinal);
                var editions = scenario switch
                {
                    "ambiguous" => new[] { Edition(Release, Group), Edition(anotherGroup, anotherGroup) },
                    "wrong-artist" => [Edition(Release, Group, second: "Not Artist B")],
                    "pseudo-only" => [Edition(Release, Group, status: "Pseudo-Release")],
                    _ => [Edition(Release, Group), Edition(anotherGroup, anotherGroup, status: "Pseudo-Release")]
                };
                return Json(new { count = editions.Length, releases = editions });
            }
            Assert.Equal(HttpMethod.Head, request.Method);
            if (scenario == "no-edition-cover" && path == $"/release/{Release}/front-500")
                return new(HttpStatusCode.NotFound);
            return Redirect(FixtureUrl);
        }));
        var lookup = NewLookup(client);
        var cover = await lookup.FindAsync(Album, TestContext.Current.CancellationToken);
        if (scenario is "translated" or "no-edition-cover")
        {
            Assert.Equal(FixtureUrl, cover?.ImageUrl.AbsoluteUri);
            var expected = new List<string> { "/ws/2/release/", $"/release/{Release}/front-500" };
            if (scenario == "no-edition-cover") expected.Add($"/release-group/{Group}/front-500");
            Assert.Equal(expected, calls);
        }
        else
        {
            Assert.Null(cover);
            Assert.Equal(scenario == "ambiguous" ? new[] { "/ws/2/release/" } : new[] { "/ws/2/release/", "/ws/2/release-group/" }, calls);
        }
    }

    [Theory]
    [InlineData("ambiguous")]
    [InlineData("unequal")]
    [InlineData("truncated")]
    [InlineData("oversized")]
    [InlineData("malformed")]
    public async Task UnknownOrUnsafeMatchesDoNotAskTheArchive(string outcome)
    {
        var count = 0;
        using var client = new HttpClient(new Handler((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            count++;
            if (request.RequestUri!.AbsolutePath == "/ws/2/release/")
                return Json(new { count = 0, releases = Array.Empty<object>() });
            return outcome switch
            {
                "ambiguous" => Search((Group, Album.Album, "Artist A", " & ", "Artist B"), (Release, Album.Album, "Artist A", " & ", "Artist B")),
                "unequal" => Search((Group, "Fixture Album (Deluxe)", "Artist A", " & ", "Artist B")),
                "truncated" => Json(new Dictionary<string, object> { ["count"] = 100, ["release-groups"] = Array.Empty<object>() }),
                "oversized" => new(HttpStatusCode.OK) { Content = new StringContent(new string(' ', 300_000)) },
                _ => new(HttpStatusCode.OK) { Content = new StringContent("not JSON") }
            };
        }));
        var lookup = NewLookup(client);
        var ct = TestContext.Current.CancellationToken;
        Assert.Null(await lookup.FindAsync(Album, ct));
        Assert.Null(await lookup.FindAsync(Album, ct));
        Assert.Equal(2, count);
    }

    [Fact]
    public async Task HonorsRateLimitAcrossAlbumKeys()
    {
        var count = 0;
        var clock = new FakeClock();
        using var client = new HttpClient(new Handler((_, _) =>
        {
            count++;
            return new(HttpStatusCode.TooManyRequests) { Headers = { RetryAfter = new(TimeSpan.FromSeconds(120)) } };
        }));
        var lookup = NewLookup(client, clock);
        var ct = TestContext.Current.CancellationToken;
        Assert.Null(await lookup.FindAsync(Album, ct));
        Assert.Null(await lookup.FindAsync(PublicAlbumKey.FromTags("Next Synthetic Album", "Other artist", null)!, ct));
        Assert.Equal(1, count);
        clock.UtcNow += TimeSpan.FromSeconds(121);
        Assert.Null(await lookup.FindAsync(Album, ct));
        Assert.Equal(2, count);
    }

    [Fact]
    public async Task TransientCacheCannotGrowBeyondItsBound()
    {
        var count = 0;
        using var client = new HttpClient(new Handler((_, _) =>
        {
            count++;
            return new(HttpStatusCode.InternalServerError);
        }));
        var clock = new FakeClock();
        var lookup = NewLookup(client, clock);
        var ct = TestContext.Current.CancellationToken;
        for (var i = 0; i < 129; i++)
        {
            await lookup.FindAsync(PublicAlbumKey.FromTags("Synthetic Release " + i, "Artist", null)!, ct);
            clock.UtcNow += TimeSpan.FromMilliseconds(100);
        }
        Assert.Equal(129, count);
        await lookup.FindAsync(PublicAlbumKey.FromTags("Synthetic Release 128", "Artist", null)!, ct);
        Assert.Equal(129, count);
        await lookup.FindAsync(PublicAlbumKey.FromTags("Synthetic Release 0", "Artist", null)!, ct);
        Assert.Equal(130, count);
    }

    [Fact]
    public async Task CoverLookupWaitsForDiscordAndNeverPublishesThePreviousAlbumsLateResult()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var ct = deadline.Token;
        var started = Channel.CreateUnbounded<PendingCover>();
        var connected = new TaskCompletionSource<IPresenceSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = new FakeDiscord();
        var publisher = new DiscordPresencePublisher(_ => { }, (_, token) => connected.Task.WaitAsync(token), spacing: TimeSpan.Zero)
        {
            ResolveCoverAsync = (album, token) =>
            {
                var work = new PendingCover(album, token);
                started.Writer.TryWrite(work);
                return work.Result.Task; // Simulate a provider that can finish even after cancellation.
            }
        };
        var a = new PresenceActivity("Fixture track A", "Fixture credit A", null, null);
        var b = a with { Details = "Fixture track B", State = "Fixture credit B" };
        var albumB = PublicAlbumKey.FromTags("Fixture album 2", "Fixture credit B", null)!;
        var coverB = PublicAlbumCover.FromArchiveRedirect(new Uri(FixtureUrl.Replace("123456789", "234567890", StringComparison.Ordinal)))!;
        try
        {
            publisher.Set("123456789012345678", a, coverKey: Album);
            Assert.False(started.Reader.TryRead(out _));
            connected.SetResult(session);
            Assert.Equal(a, await session.Next(ct));
            var pendingA = await started.Reader.ReadAsync(ct);
            Assert.Equal(Album, pendingA.Album);

            publisher.Set("123456789012345678", b, coverKey: albumB);
            Assert.True(pendingA.Token.IsCancellationRequested);
            Assert.Equal(b, await session.Next(ct));
            var pendingB = await started.Reader.ReadAsync(ct);
            Assert.Equal(albumB, pendingB.Album);
            pendingA.Result.SetResult(PublicAlbumCover.FromArchiveRedirect(new Uri(FixtureUrl)));
            pendingB.Result.SetResult(coverB);
            Assert.Equal(b with { Cover = coverB }, await session.Next(ct));

            publisher.Set(null, null);
            Assert.Null(await session.Next(ct));
        }
        finally { await publisher.StopAsync().WaitAsync(ct); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DiscordRejectionOfPublicImageTriesOptedInTileBeforeDroppingAssets(bool rejectTile)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var ct = deadline.Token;
        var session = new FakeDiscord { RejectCovers = true, RejectFallback = rejectTile };
        var cover = PublicAlbumCover.FromArchiveRedirect(new Uri(FixtureUrl))!;
        var resolveCount = 0;
        var publisher = new DiscordPresencePublisher(_ => { }, (_, _) => Task.FromResult<IPresenceSession>(session), spacing: TimeSpan.Zero)
        {
            ResolveCoverAsync = (_, _) =>
            {
                Interlocked.Increment(ref resolveCount);
                return Task.FromResult<PublicAlbumCover?>(cover);
            }
        };
        var plain = new PresenceActivity("Fixture title", "Fixture timed line", 1000, 1080)
        {
            IsSyncedLyric = true,
            ShowGitHubButton = true
        };

        try
        {
            publisher.Set("123456789012345678", plain, coverKey: Album, useFallbackTile: true);
            Assert.Equal(plain, await session.Next(ct));
            Assert.Equal(plain with { Cover = cover }, await session.Next(ct));
            Assert.Equal(plain with { UseFallbackTile = true }, await session.Next(ct));
            if (rejectTile) Assert.Equal(plain, await session.Next(ct));
            Assert.Equal(1, resolveCount);
            publisher.Set(null, null);
            Assert.Null(await session.Next(ct));
        }
        finally { await publisher.StopAsync().WaitAsync(ct); }
    }

    [Fact]
    public async Task DiscordRejectionOfImageFallsBackToTheSameTextActivity()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var ct = deadline.Token;
        var session = new FakeDiscord { RejectCovers = true };
        var cover = PublicAlbumCover.FromArchiveRedirect(new Uri(FixtureUrl))!;
        var publisher = new DiscordPresencePublisher(_ => { }, (_, _) => Task.FromResult<IPresenceSession>(session), spacing: TimeSpan.Zero)
        {
            ResolveCoverAsync = (_, _) => Task.FromResult<PublicAlbumCover?>(cover)
        };
        var plain = new PresenceActivity("Fixture title", "Fixture credit", 1000, 1080);
        try
        {
            publisher.Set("123456789012345678", plain, coverKey: Album);
            Assert.Equal(plain, await session.Next(ct));
            Assert.Equal(plain with { Cover = cover }, await session.Next(ct));
            Assert.Equal(plain, await session.Next(ct));
        }
        finally { await publisher.StopAsync().WaitAsync(ct); }
    }

    [Fact]
    public async Task SuccessfulLookupSurvivesRestartAndTheOldInMemoryExpiration()
    {
        using var profile = new TemporaryCoverProfile();
        var calls = 0;
        using var client = new HttpClient(new Handler((request, _) =>
        {
            calls++;
            return request.Method == HttpMethod.Get ? ExactEdition(Album) : Redirect(FixtureUrl);
        }));
        var clock = new FakeClock();
        var ct = TestContext.Current.CancellationToken;
        var first = NewLookup(client, clock, profile.Paths);
        Assert.Equal(FixtureUrl, (await first.FindAsync(Album, ct))?.ImageUrl.AbsoluteUri);
        Assert.Equal(2, calls);
        var file = await File.ReadAllTextAsync(profile.Paths.DiscordCoverCacheFile, ct);
        Assert.DoesNotContain(Album.Artist, file, StringComparison.Ordinal);
        Assert.DoesNotContain(Album.Album, file, StringComparison.Ordinal);
        using var document = JsonDocument.Parse(file);
        var entry = Assert.Single(document.RootElement.EnumerateObject());
        Assert.Equal(PublicAlbumCoverCache.KeyFor(Album), entry.Name);
        Assert.Equal(FixtureUrl, entry.Value.GetString());

        clock.UtcNow += TimeSpan.FromDays(31);
        var sameAlbum = PublicAlbumKey.FromTags(Album.Album.ToLowerInvariant(), Album.Artist.ToUpperInvariant(), null)!;
        Assert.Equal(FixtureUrl, (await NewLookup(client, clock, profile.Paths).FindAsync(sameAlbum, ct))?.ImageUrl.AbsoluteUri);
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DefinitiveMissesPersistButExpire(bool missingFromArchive)
    {
        using var profile = new TemporaryCoverProfile();
        var calls = 0;
        using var client = new HttpClient(new Handler((request, _) =>
        {
            calls++;
            if (request.Method == HttpMethod.Head) return new(HttpStatusCode.NotFound);
            if (missingFromArchive) return ExactEdition(Album);
            return request.RequestUri!.AbsolutePath == "/ws/2/release/"
                ? Json(new { count = 0, releases = Array.Empty<object>() }) : Search();
        }));
        var clock = new FakeClock();
        var ct = TestContext.Current.CancellationToken;
        Assert.Null(await NewLookup(client, clock, profile.Paths).FindAsync(Album, ct));
        var initial = missingFromArchive ? 3 : 2;
        Assert.Equal(initial, calls);
        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(profile.Paths.DiscordCoverCacheFile, ct));
        var miss = Assert.Single(doc.RootElement.EnumerateObject());
        Assert.Equal(PublicAlbumCoverCache.KeyFor(Album), miss.Name);
        Assert.Equal(clock.UtcNow.AddDays(7).ToUnixTimeSeconds(), miss.Value.GetInt64());

        clock.UtcNow += TimeSpan.FromDays(6);
        Assert.Null(await NewLookup(client, clock, profile.Paths).FindAsync(Album, ct));
        Assert.Equal(initial, calls);
        clock.UtcNow += TimeSpan.FromDays(1);
        Assert.Null(await NewLookup(client, clock, profile.Paths).FindAsync(Album, ct));
        Assert.Equal(initial * 2, calls);
    }

    [Theory]
    [InlineData("unavailable")]
    [InlineData("timeout")]
    [InlineData("throttled")]
    [InlineData("invalid payload")]
    [InlineData("invalid UTF-8")]
    [InlineData("incomplete")]
    [InlineData("missing id")]
    [InlineData("ambiguous")]
    [InlineData("untrusted thumbnail")]
    public async Task InconclusiveOrFailedResultsNeverBecomeDurableMisses(string scenario)
    {
        using var profile = new TemporaryCoverProfile();
        var calls = 0;
        using var client = new HttpClient(new Handler((request, _) =>
        {
            calls++;
            if (scenario == "untrusted thumbnail")
                return request.Method == HttpMethod.Get ? ExactEdition(Album) : Redirect("https://example.invalid/file.jpg");
            return scenario switch
            {
                "unavailable" => new(HttpStatusCode.ServiceUnavailable),
                "timeout" => throw new OperationCanceledException("Simulated provider timeout"),
                "throttled" => new(HttpStatusCode.TooManyRequests),
                "invalid payload" => new(HttpStatusCode.OK) { Content = new StringContent("not JSON") },
                "invalid UTF-8" => new(HttpStatusCode.OK) { Content = new ByteArrayContent(
                    [.. Encoding.UTF8.GetBytes("{\"count\":1,\"releases\":[{\"id\":\"" + Release + "\",\"title\":\""),
                      0xFF, .. "\"}]}"u8]) },
                "incomplete" => Json(new { count = 21, releases = Array.Empty<object>() }),
                "missing id" => ExactEdition(Album, "bad id"),
                "ambiguous" => Json(new { count = 2, releases = new[]
                    { Edition(Album, Release, Group), Edition(Album, Group, Release) } }),
                _ => throw new InvalidOperationException()
            };
        }));
        var ct = TestContext.Current.CancellationToken;
        var expected = scenario == "untrusted thumbnail" ? 2 : 1;
        Assert.Null(await NewLookup(client, paths: profile.Paths).FindAsync(Album, ct));
        Assert.False(File.Exists(profile.Paths.DiscordCoverCacheFile));
        Assert.Equal(expected, calls);
        Assert.Null(await NewLookup(client, paths: profile.Paths).FindAsync(Album, ct));
        Assert.Equal(expected * 2, calls);
    }

    [Fact]
    public async Task ACacheFileCannotInjectAnUntrustedUrl()
    {
        using var profile = new TemporaryCoverProfile();
        var ct = TestContext.Current.CancellationToken;
        var key = PublicAlbumCoverCache.KeyFor(Album);
        await File.WriteAllTextAsync(profile.Paths.DiscordCoverCacheFile,
            JsonSerializer.Serialize(new Dictionary<string, string> { [key] = FixtureUrl + "?unexpected=data" }), ct);
        var calls = 0;
        using var client = new HttpClient(new Handler((request, _) =>
        {
            calls++;
            return request.Method == HttpMethod.Get ? ExactEdition(Album) : Redirect(FixtureUrl);
        }));
        Assert.Equal(FixtureUrl, (await NewLookup(client, paths: profile.Paths).FindAsync(Album, ct))?.ImageUrl.AbsoluteUri);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task InvalidUtf8CacheEntriesDoNotHideGoodEntriesOrPreventAColdLookup()
    {
        using var profile = new TemporaryCoverProfile();
        var ct = TestContext.Current.CancellationToken;
        var key = PublicAlbumCoverCache.KeyFor(Album);
        var other = PublicAlbumKey.FromTags("Other fixture album", "Fixture artist", null)!;
        var otherKey = PublicAlbumCoverCache.KeyFor(other);
        await File.WriteAllBytesAsync(profile.Paths.DiscordCoverCacheFile,
            [.. Encoding.UTF8.GetBytes("{\"" + otherKey + "\":\"" + FixtureUrl + "\",\"" + key + "\":\""),
                0xFF, .. "\",\""u8, 0xFF, .. "\":null}"u8], ct);
        var calls = 0;
        using var client = new HttpClient(new Handler((request, _) =>
        {
            calls++;
            return request.Method == HttpMethod.Get ? ExactEdition(Album) : Redirect(FixtureUrl);
        }));
        var lookup = NewLookup(client, paths: profile.Paths);
        Assert.Equal(FixtureUrl, (await lookup.FindAsync(other, ct))?.ImageUrl.AbsoluteUri);
        Assert.Equal(0, calls);
        Assert.Equal(FixtureUrl, (await lookup.FindAsync(Album, ct))?.ImageUrl.AbsoluteUri);
        Assert.Equal(2, calls);
        Assert.Equal(FixtureUrl, (await NewLookup(client, paths: profile.Paths).FindAsync(Album, ct))?.ImageUrl.AbsoluteUri);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task BoundedMissesDoNotEvictSavedCovers()
    {
        using var profile = new TemporaryCoverProfile();
        var ct = TestContext.Current.CancellationToken;
        var clock = new FakeClock();
        var digest = PublicAlbumCoverCache.KeyFor(Album);
        var entries = new Dictionary<string, object> { [digest] = FixtureUrl };
        for (var i = 0; i <= PublicAlbumCoverCache.MissLimit; i++)
            entries[i.ToString("X64")] = clock.UtcNow.AddDays(7).ToUnixTimeSeconds();
        await File.WriteAllTextAsync(profile.Paths.DiscordCoverCacheFile, JsonSerializer.Serialize(entries), ct);

        var cache = new PublicAlbumCoverCache(profile.Paths, clock);
        Assert.Equal(FixtureUrl, (await cache.ReadAsync(digest, ct)).Cover?.ImageUrl.AbsoluteUri);
        var other = PublicAlbumCoverCache.KeyFor(PublicAlbumKey.FromTags("Fixture record B", "Fixture artist", null)!);
        await cache.RememberAsync(other, null, ct);
        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(profile.Paths.DiscordCoverCacheFile, ct));
        Assert.Equal(PublicAlbumCoverCache.MissLimit + 1, doc.RootElement.EnumerateObject().Count());
        Assert.Equal(FixtureUrl, doc.RootElement.GetProperty(digest).GetString());
    }

    [Fact]
    public async Task DelayAndGitHubEditsKeepTheSameCoverWithoutReconnectOrLookup()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var ct = deadline.Token;
        var session = new FakeDiscord();
        var calls = 0;
        var connects = 0;
        var cover = PublicAlbumCover.FromArchiveRedirect(new Uri(FixtureUrl))!;
        var publisher = new DiscordPresencePublisher(_ => { }, (_, _) =>
        {
            Interlocked.Increment(ref connects);
            return Task.FromResult<IPresenceSession>(session);
        }, spacing: TimeSpan.Zero)
        {
            ResolveCoverAsync = (_, _) =>
            {
                Interlocked.Increment(ref calls);
                return Task.FromResult<PublicAlbumCover?>(cover);
            }
        };
        var plain = new PresenceActivity("Fixture title", "Fixture credit", 1000, 1080);
        try
        {
            publisher.Set("123456789012345678", plain, coverKey: Album);
            Assert.Equal(plain, await session.Next(ct));
            Assert.Equal(plain with { Cover = cover }, await session.Next(ct));
            publisher.SetUpdateDelay(.5);
            publisher.Set("123456789012345678", plain with { ShowGitHubButton = true }, coverKey: Album);
            Assert.Equal(plain with { Cover = cover, ShowGitHubButton = true }, await session.Next(ct));
            publisher.SetUpdateDelay(10);
            publisher.Set("123456789012345678", plain, coverKey: Album);
            Assert.Equal(plain with { Cover = cover }, await session.Next(ct));
            Assert.Equal(1, calls);
            Assert.Equal(1, connects);
        }
        finally { await publisher.StopAsync().WaitAsync(ct); }
    }

    private static object Edition(PublicAlbumKey album, string id = Release, string group = Group) =>
        new Dictionary<string, object>
        {
            ["id"] = id, ["title"] = album.Album, ["status"] = "Official", ["release-group"] = new { id = group },
            ["artist-credit"] = new[] { new { name = album.Artist } }
        };

    private static HttpResponseMessage ExactEdition(PublicAlbumKey album, string id = Release) =>
        Json(new { count = 1, releases = new[] { Edition(album, id) } });

    private sealed class TemporaryCoverProfile : IDisposable
    {
        public AppPaths Paths { get; } = new(Path.Combine(Path.GetTempPath(), "dextro-cover-" + Guid.NewGuid().ToString("N")));

        public TemporaryCoverProfile() => Directory.CreateDirectory(Paths.Root);

        public void Dispose()
        {
            File.Delete(Paths.DiscordCoverCacheFile);
            File.Delete(Paths.DiscordCoverCacheFile + ".tmp");
            Directory.Delete(Paths.Root);
        }
    }

    private static PublicAlbumCoverLookup NewLookup(HttpClient stub, TimeProvider? clock = null, AppPaths? paths = null) =>
        new(stub, clock ?? TimeProvider.System, (client, request, cancellation) =>
            client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation), paths);

    private static HttpResponseMessage Redirect(string url) =>
        new(HttpStatusCode.TemporaryRedirect) { Headers = { Location = new Uri(url) } };

    private static HttpResponseMessage Search(params (string Id, string Title, string First, string Join, string Last)[] groups)
    {
        var hits = groups.Select(g => new Dictionary<string, object>
        {
            ["id"] = g.Id, ["title"] = g.Title,
            ["artist-credit"] = new[] { new { name = g.First, joinphrase = g.Join }, new { name = g.Last, joinphrase = "" } }
        });
        return Json(new Dictionary<string, object> { ["count"] = groups.Length, ["release-groups"] = hits.ToArray() });
    }

    private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
    };

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(respond(request, cancellationToken));
        }
    }

    private sealed class FakeClock : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    private sealed record PendingCover(PublicAlbumKey Album, CancellationToken Token)
    {
        public TaskCompletionSource<PublicAlbumCover?> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class FakeDiscord : IPresenceSession
    {
        private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Channel<PresenceActivity?> _writes = Channel.CreateUnbounded<PresenceActivity?>();
        public bool RejectCovers { get; init; }
        public bool RejectFallback { get; init; }
        public Task Ended => _ended.Task;

        public async Task SetAsync(PresenceActivity? activity, CancellationToken cancellation)
        {
            await _writes.Writer.WriteAsync(activity, cancellation);
            if ((RejectCovers && activity?.Cover is not null) || (RejectFallback && activity?.UseFallbackTile == true))
                throw new DiscordRejectedException();
        }

        public ValueTask DisposeAsync() { _ended.TrySetResult(); return ValueTask.CompletedTask; }

        internal ValueTask<PresenceActivity?> Next(CancellationToken cancellation) => _writes.Reader.ReadAsync(cancellation);
    }
}
