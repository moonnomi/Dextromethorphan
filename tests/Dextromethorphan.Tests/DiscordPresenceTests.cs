using Dextromethorphan.App.ViewModels;
using System.Buffers.Binary;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Dextromethorphan.App.WindowsIntegration;
using Dextromethorphan.Core.Models;
using Dextromethorphan.Infrastructure.Library;

namespace Dextromethorphan.Tests;

public sealed class DiscordPresenceTests
{
    private const string TestId = "123456789012345678";
    private static readonly Track Song = new() { Path = @"C:\fixture\private.flac", Title = "One", Artist = "Two", Album = "Three", ArtworkPath = @"C:\cover.jpg" };

    [Fact]
    public void LyricChangesCanUseAnEarlySlotButNeverFloodTheRollingWindow()
    {
        var cadence = new DiscordActivityCadence();
        var now = TimeSpan.Zero;
        Assert.Equal(TimeSpan.Zero, cadence.Delay(now, changedLyric: true));
        cadence.Record(now);
        Assert.Equal(TimeSpan.FromSeconds(1), cadence.Delay(now, changedLyric: true));
        Assert.Equal(TimeSpan.FromMilliseconds(4100), cadence.Delay(now, changedLyric: false));
        now += TimeSpan.FromSeconds(1);
        cadence.Record(now);
        Assert.Equal(TimeSpan.FromMilliseconds(4100), cadence.Delay(now, changedLyric: true));
        var sent = new List<TimeSpan> { TimeSpan.Zero, now };
        for (var i = 0; i < 25; i++)
        {
            now += cadence.Delay(now, changedLyric: true);
            cadence.Record(now);
            Assert.True(sent.Count(t => now - t < TimeSpan.FromSeconds(20)) < 5);
            sent.Add(now);
        }
        now += TimeSpan.FromSeconds(25);
        Assert.Equal(TimeSpan.Zero, cadence.Delay(now, changedLyric: true));
        cadence.Record(now);
        Assert.Equal(TimeSpan.FromSeconds(1), cadence.Delay(now, changedLyric: true));
    }

    [Fact]
    public void PreferredDelayUsesSpareTimeButCannotExceedRollingBudgetOnReconnect()
    {
        var cadence = new DiscordActivityCadence();
        var fast = TimeSpan.FromMilliseconds(500);
        var slow = TimeSpan.FromSeconds(10);
        cadence.Record(TimeSpan.Zero);
        Assert.Equal(fast, cadence.Delay(TimeSpan.Zero, changedLyric: true, updateDelay: fast));
        Assert.Equal(slow, cadence.Delay(TimeSpan.Zero, changedLyric: true, updateDelay: slow));
        Assert.Equal(TimeSpan.FromMilliseconds(4100), cadence.Delay(TimeSpan.Zero, changedLyric: false, updateDelay: fast));

        for (var i = 1; i < 5; i++)
        {
            var now = TimeSpan.FromSeconds(i);
            Assert.Equal(TimeSpan.Zero, cadence.Delay(now, changedLyric: false, updateDelay: slow, firstOnConnection: true));
            cadence.Record(now);
        }
        Assert.Equal(TimeSpan.FromMilliseconds(16_100), cadence.Delay(TimeSpan.FromSeconds(4),
            changedLyric: true, updateDelay: fast, firstOnConnection: true));
    }

    [Theory]
    [InlineData(-5, .5)]
    [InlineData(.5, .5)]
    [InlineData(.76, 1)]
    [InlineData(28, 10)]
    [InlineData(double.NaN, 1)]
    [InlineData(double.PositiveInfinity, 1)]
    public void ValidatesDelayEvenForImportedSettings(double supplied, double expected) =>
        Assert.Equal(expected, new DiscordPresenceOptions { UpdateDelaySeconds = supplied }.Normalize().UpdateDelaySeconds);

    [Fact]
    public void OnlyAnExplicitOptInAddsTheFixedGitHubButton()
    {
        var options = new AppSettings().DiscordPresence;
        Assert.Equal(1, options.UpdateDelaySeconds);
        Assert.False(options.ShowGitHubButton);
        var normal = PresenceActivity.Create(options, Song, default, default, 1, DateTimeOffset.UnixEpoch);
        var withLink = PresenceActivity.Create(options with { ShowGitHubButton = true }, Song, default, default, 1, DateTimeOffset.UnixEpoch);
        Assert.False(normal.ShowGitHubButton);
        Assert.Equal(normal with { ShowGitHubButton = true }, withLink);
    }

    [Fact]
    public void SharesOneShortTimedLyricOnlyWithItsOwnOptIn()
    {
        var at = DateTimeOffset.FromUnixTimeSeconds(1000);
        var settings = new DiscordPresenceOptions { ShareTime = true };
        var given = "First  bit\nsecond bit";
        var normal = PresenceActivity.Create(settings, Song, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(60), 1, at, given);
        Assert.Equal(Song.Artist, normal.State);
        var shared = settings with { ShareSyncedLyric = true };
        var withLyric = PresenceActivity.Create(shared, Song, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(60), 1, at, given);
        Assert.Equal(normal.Details, withLyric.Details);
        Assert.Equal(normal.Start, withLyric.Start);
        Assert.Equal(normal.End, withLyric.End);
        Assert.Equal("\u266A First bit second bit", withLyric.State);
        Assert.Equal(Song.Artist, PresenceActivity.Create(shared, Song, default, default, 1, at, " \r\n ").State);
        var clipped = PresenceActivity.FormatLyric(new string('a', 70) + "\U0001F319\U0001F319")!;
        Assert.Equal("\u266A " + new string('a', 70) + "\U0001F319\u2026", clipped);
    }

    [Fact]
    public void PrimaryLyricQueryUsesTheCommittedPositionWithoutMovingUiHighlight()
    {
        static LyricLineViewModel V(int start, int end, string text, LyricLineRole role) =>
            new(new LyricLine(TimeSpan.FromSeconds(start), TimeSpan.FromSeconds(end), text, []) { Role = role });
        var first = V(2, 4, "first", LyricLineRole.Primary);
        var other = V(2, 4, "translation", LyricLineRole.Translation);
        var second = V(7, 10, "second", LyricLineRole.Primary);
        var instrumental = V(11, 13, "instrumental", LyricLineRole.Instrumental);
        var timeline = new LyricPlaybackTimeline([first, other, second, instrumental]);
        timeline.Update(TimeSpan.FromSeconds(3), false);
        Assert.True(first.IsActive);
        Assert.Same(second.Line, timeline.PrimaryAt(TimeSpan.FromSeconds(8)));
        Assert.True(first.IsActive);
        Assert.False(second.IsActive);
        Assert.Null(timeline.PrimaryAt(TimeSpan.FromSeconds(1)));
        Assert.Null(timeline.PrimaryAt(TimeSpan.FromSeconds(4)));
        Assert.Null(timeline.PrimaryAt(TimeSpan.FromSeconds(12)));
    }

    [Fact]
    public void SharingIsOffUntilEnabledAndGenericWhenAllFieldsAreOff()
    {
        var options = new AppSettings().DiscordPresence;
        Assert.False(options.Enabled);
        Assert.Empty(options.ApplicationId);
        var result = PresenceActivity.Create(options with { ShareTitle = false, ShareArtist = false }, Song, default, TimeSpan.FromSeconds(60), 1, DateTimeOffset.UnixEpoch);
        Assert.Equal(new PresenceActivity("Listening to music", null, null, null), result);
    }

    [Theory]
    [InlineData("123456789012345678", "123456789012345678")]
    [InlineData(" 123456789012345678 ", "123456789012345678")]
    [InlineData("0", "")]
    [InlineData("012345678901234567", "")]
    [InlineData("123a456789012345678", "")]
    [InlineData("not-a-public-application-id", "")]
    [InlineData("99999999999999999999", "")]
    public void OnlyPublicSnowflakesMayBePersisted(string value, string expected) =>
        Assert.Equal(expected, DiscordPresenceOptions.PublicId(value));

    [Fact]
    public void ClockTracksSeekAndRateAndNoPathsOrUnsupportedFieldsEscape()
    {
        var result = PresenceActivity.Create(new() { ShareTitle = true, ShareArtist = true, ShareAlbum = true, ShareTime = true },
            Song, TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(100), 2, DateTimeOffset.FromUnixTimeSeconds(1000));
        Assert.Equal(new PresenceActivity("One", "Two · Three", 990, 1040), result);
        var secret = PresenceActivity.Create(new() { ShareTitle = true, ShareArtist = true, ShareAlbum = true },
            Song with { Title = Song.Path, Artist = "file:///C:/Users/private", Album = "/home/private/music" }, default, default, 1, DateTimeOffset.UnixEpoch);
        Assert.Equal("Listening to music", secret.Details); Assert.Null(secret.State);
        var unicode = PresenceActivity.Create(new(), Song with { Title = new string('a',125) + "🌙" }, default, default, 1, DateTimeOffset.UnixEpoch);
        Assert.Equal(125, unicode.Details.Length);
        Assert.Equal("One", PresenceActivity.Create(new() {ShareArtist=false,ShareAlbum=false},Song,default,default,1,DateTimeOffset.UnixEpoch).Details);
    }

    [Fact]
    public void LocalRpcMetadataAndLegacyLyricsFitTheUtf8FieldBudgetWithoutBreakingTextElements()
    {
        var unicode = Song with { Title = new string('\u3042', 126), Artist = new string('\u00E9', 126), Album = new string('\u985E', 126) };
        var metadata = PresenceActivity.Create(new() { ShareAlbum = true }, unicode, default, default, 1, DateTimeOffset.UnixEpoch);
        Assert.Equal(new string('\u3042', 42), metadata.Details);
        Assert.Equal(new string('\u00E9', 64), metadata.State);
        Assert.Equal(126, Encoding.UTF8.GetByteCount(metadata.Details));
        Assert.Equal(128, Encoding.UTF8.GetByteCount(metadata.State!));

        const string joinedEmoji = "\U0001F469\u200D\U0001F4BB";
        var legacy = PresenceActivity.FormatLyric(string.Concat(Enumerable.Repeat(joinedEmoji, 14)))!;
        Assert.Equal("\u266A " + string.Concat(Enumerable.Repeat(joinedEmoji, 11)) + "\u2026", legacy);
        Assert.Equal(128, Encoding.UTF8.GetByteCount(legacy));
        Assert.Equal("\u266A " + new string('x', 71) + "\u2026", PresenceActivity.FormatLyric(new string('x', 71) + "e\u0301"));
        Assert.Equal("\u266A " + new string('\u6B4C', 40) + "\u2026", PresenceActivity.FormatLyric(new string('\u6B4C', 72)));
        Assert.Equal("\u266A " + new string('\u6B4C', 41), PresenceActivity.FormatLyric(new string('\u6B4C', 41)));
    }

    private sealed record Write(PresenceActivity? Activity);
    private sealed class FakeSession : IPresenceSession
    {
        internal readonly Channel<Write> Writes = Channel.CreateUnbounded<Write>();
        internal readonly TaskCompletionSource Closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Ended => Closed.Task;
        public Task SetAsync(PresenceActivity? activity, CancellationToken ct) => Writes.Writer.WriteAsync(new(activity), ct).AsTask();
        public ValueTask DisposeAsync() { Closed.TrySetResult(); return ValueTask.CompletedTask; }
        public async Task<PresenceActivity?> Next(CancellationToken token) => (await Writes.Reader.ReadAsync(token)).Activity;
    }

    [Fact]
    public async Task DisablingDuringHandshakeCannotPublishStaleActivity()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5)); var ct = deadline.Token;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var open = new TaskCompletionSource<IPresenceSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var socket = new FakeSession();
        var pub = new DiscordPresencePublisher(_ => { }, (id, _) => { entered.TrySetResult(); return open.Task; });
        try
        {
            pub.Set(TestId, new("Private title", null, null, null));
            await entered.Task.WaitAsync(ct);
            pub.Set(null, null);
            open.SetResult(socket);
            await socket.Ended.WaitAsync(ct);
            while (socket.Writes.Reader.TryRead(out var w)) Assert.Null(w.Activity);
        }
        finally { await pub.StopAsync().WaitAsync(ct); }
    }

    [Fact]
    public async Task ReconnectsAndClearsOnDisableWithoutSendingWhileIdle()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5)); var ct = deadline.Token;
        int tries = 0; var socket = new FakeSession();
        var pub = new DiscordPresencePublisher(_ => { }, (id, _) =>
            Interlocked.Increment(ref tries) == 1 ? Task.FromException<IPresenceSession>(new IOException()) : Task.FromResult<IPresenceSession>(socket),
            TimeSpan.FromMilliseconds(15), TimeSpan.Zero);
        try
        {
            Assert.Equal(0, tries);
            var first = new PresenceActivity("First", "Artist", 10, 120);
            pub.Set(TestId, first); Assert.Equal(first, await socket.Next(ct)); Assert.Equal(2, tries);
            var next = first with { Details = "Next" };
            pub.Set(TestId, next); Assert.Equal(next, await socket.Next(ct));
            pub.Set(null, null); Assert.Null(await socket.Next(ct)); await socket.Ended.WaitAsync(ct);
            Assert.Equal(2, tries);
        }
        finally { await pub.StopAsync().WaitAsync(ct); }
    }

    [Fact]
    public async Task WindowsPipeHandshakeHeartbeatPublishAndClearMatchDiscordFrames()
    {
        // Unique synthetic name, never a real discord-ipc-* pipe.
        var name = "dextro-fixture-" + Guid.NewGuid().ToString("N");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8)); var ct = deadline.Token;
        await using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var client = new NamedPipeClientStream(".",name,PipeDirection.InOut,PipeOptions.Asynchronous);
        await Task.WhenAll(server.WaitForConnectionAsync(ct),client.ConnectAsync(ct));
        var connect = DiscordPipeSession.HandshakeAsync(client, TestId, ct);
        async Task<(int Op,JsonElement Json)> Read()
        {
            var header = new byte[8]; await server.ReadExactlyAsync(header,ct);
            var b = new byte[BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4))]; await server.ReadExactlyAsync(b,ct);
            using var doc=JsonDocument.Parse(b); return (BinaryPrimitives.ReadInt32LittleEndian(header),doc.RootElement.Clone());
        }
        async Task Send(int opcode, object body)
        {
            var json=JsonSerializer.SerializeToUtf8Bytes(body); var head=new byte[8];
            BinaryPrimitives.WriteInt32LittleEndian(head,opcode); BinaryPrimitives.WriteInt32LittleEndian(head.AsSpan(4),json.Length);
            await server.WriteAsync(head,ct); await server.WriteAsync(json,ct);
        }
        var hs=await Read(); Assert.Equal(0,hs.Op); Assert.Equal(1,hs.Json.GetProperty("v").GetInt32()); Assert.Equal(TestId,hs.Json.GetProperty("client_id").GetString());
        await Send(1,new{cmd="DISPATCH",evt="READY"}); await using var ipc=await connect;
        await Send(3,new{probe=true}); var pong=await Read(); Assert.Equal(4,pong.Op); Assert.True(pong.Json.GetProperty("probe").GetBoolean());
        var active=ipc.SetAsync(new("Track","Artist",10,120),ct); var set=await Read();
        Assert.Equal(1,set.Op); Assert.Equal("SET_ACTIVITY",set.Json.GetProperty("cmd").GetString());
        var args=set.Json.GetProperty("args"); Assert.Equal(Environment.ProcessId,args.GetProperty("pid").GetInt32());
        var fields=args.GetProperty("activity"); Assert.Equal(2,fields.GetProperty("type").GetInt32());
        Assert.Equal("Track",fields.GetProperty("details").GetString()); Assert.Equal("Artist",fields.GetProperty("state").GetString());
        Assert.Equal(120L,fields.GetProperty("timestamps").GetProperty("end").GetInt64());
        Assert.Equal(new[]{"details","state","timestamps","type"},fields.EnumerateObject().Select(p=>p.Name).Order().ToArray());
        await Send(1,new{cmd="SET_ACTIVITY",nonce=set.Json.GetProperty("nonce").GetString()}); await active;
        var cover=PublicAlbumCover.FromArchiveRedirect(new Uri(DiscordAlbumCoverTests.FixtureUrl))!;
        var withCover=ipc.SetAsync(new PresenceActivity("Track","Artist",10,120) { Cover=cover },ct);
        var image=(await Read()).Json;
        var assets=image.GetProperty("args").GetProperty("activity").GetProperty("assets");
        Assert.Equal(DiscordAlbumCoverTests.FixtureUrl, assets.GetProperty("large_image").GetString());
        Assert.Equal("large_image", Assert.Single(assets.EnumerateObject()).Name);
        await Send(1,new{cmd="SET_ACTIVITY",nonce=image.GetProperty("nonce").GetString()}); await withCover;
        var linked = new PresenceActivity("Track", "Artist", 10, 120) { Cover = cover, ShowGitHubButton = true };
        var addButton = ipc.SetAsync(linked, ct);
        var showing = (await Read()).Json;
        var activity = showing.GetProperty("args").GetProperty("activity");
        var button = Assert.Single(activity.GetProperty("buttons").EnumerateArray());
        Assert.Equal("View on GitHub", button.GetProperty("label").GetString());
        Assert.Equal("https://github.com/moonnomi/Dextromethorphan", button.GetProperty("url").GetString());
        await Send(1, new { cmd = "SET_ACTIVITY", nonce = showing.GetProperty("nonce").GetString() }); await addButton;
        var removeButton = ipc.SetAsync(linked with { ShowGitHubButton = false }, ct);
        var hiding = (await Read()).Json;
        var noButton = hiding.GetProperty("args").GetProperty("activity");
        Assert.False(noButton.TryGetProperty("buttons", out _));
        Assert.Equal(DiscordAlbumCoverTests.FixtureUrl, noButton.GetProperty("assets").GetProperty("large_image").GetString());
        await Send(1, new { cmd = "SET_ACTIVITY", nonce = hiding.GetProperty("nonce").GetString() }); await removeButton;
        var clearing=ipc.SetAsync(null,ct); var clear=await Read();
        Assert.Equal(JsonValueKind.Null,clear.Json.GetProperty("args").GetProperty("activity").ValueKind);
        await Send(1,new{cmd="SET_ACTIVITY",nonce=clear.Json.GetProperty("nonce").GetString()}); await clearing;
        var rejected=ipc.SetAsync(new("Test",null,null,null),ct);var bad=await Read();
        await Send(1,new{cmd="SET_ACTIVITY",evt="ERROR",nonce=bad.Json.GetProperty("nonce").GetString()});
        await Assert.ThrowsAsync<DiscordRejectedException>(()=>rejected);
    }
}
