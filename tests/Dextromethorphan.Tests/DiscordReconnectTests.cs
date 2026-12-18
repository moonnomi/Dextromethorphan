using System.Buffers.Binary;
using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using System.Threading.Channels;
using Dextromethorphan.App.WindowsIntegration;

namespace Dextromethorphan.Tests;

public sealed class DiscordReconnectTests
{
    private const string AppId = "123456789012345678";
    private static readonly PresenceActivity Song = new("Synthetic track title", "Synthetic artist", 100, 220);

    [Fact]
    public async Task IdleHeartbeatUsesExactEchoAndRecoversTheUnchangedSongAfterAMissedReply()
    {
        using var timeout = TestTimeout(); var ct = timeout.Token;
        await using var first = new Peer();
        await using var replacement = new Peer();
        var attempts = 0;
        var publisher = new DiscordPresencePublisher(_ => { }, async (id, token) =>
            await (Interlocked.Increment(ref attempts) == 1 ? first : replacement).ConnectAsync(id, token),
            retry: TimeSpan.FromMilliseconds(40))
        { IdleProbeInterval = TimeSpan.FromMilliseconds(100), ProbeTimeout = TimeSpan.FromMilliseconds(350) };
        try
        {
            publisher.Set(AppId, Song);  // One snapshot; no subsequent UI, track, or lyric event.
            await first.ReadyAsync(ct);
            await first.ExpectAsync(Song.Details, ct);
            var initialPing = await first.ReadAsync(ct);
            Assert.Equal(3, initialPing.Opcode);
            var nonce = Assert.Single(initialPing.Json.EnumerateObject());
            Assert.Equal("nonce", nonce.Name);
            Assert.True(Guid.TryParseExact(nonce.Value.GetString(), "N", out _));

            // The sole reader also answers server-initiated PING while awaiting PONG.
            byte[] serverPing = [1, 0, 2, 3];
            await first.WriteAsync(3, serverPing, ct);
            var clientPong = await first.ReadAsync(ct);
            Assert.Equal(4, clientPong.Opcode); Assert.Equal(serverPing, clientPong.Data);
            await first.WriteAsync(4, initialPing.Data, ct);

            var nextProbe = await first.ReadAsync(ct);
            Assert.Equal(3, nextProbe.Opcode);
            Assert.False(nextProbe.Data.AsSpan().SequenceEqual(initialPing.Data));
            Assert.Equal(1, Volatile.Read(ref attempts));  // A healthy idle connection did not publish again.
            await first.WriteAsync(4, initialPing.Data, ct);  // Stale PONG must not satisfy the new probe.

            await replacement.ReadyAsync(ct);
            var replay = await replacement.ExpectAsync(Song.Details, ct);
            Assert.Equal("Synthetic artist", replay.GetProperty("state").GetString());
            Assert.Equal(100, replay.GetProperty("timestamps").GetProperty("start").GetInt64());
            Assert.Equal(220, replay.GetProperty("timestamps").GetProperty("end").GetInt64());
            Assert.Equal(2, Volatile.Read(ref attempts));
        }
        finally { await publisher.StopAsync().WaitAsync(ct); }
    }

    [Fact]
    public async Task EndingPlaybackDuringAnOutstandingProbeStillSendsAClearAndRetiresThePipe()
    {
        using var timeout = TestTimeout(); var ct = timeout.Token;
        await using var peer = new Peer();
        var attempts = 0;
        var publisher = new DiscordPresencePublisher(_ => { }, (id, token) =>
        {
            Interlocked.Increment(ref attempts); return peer.ConnectAsync(id, token);
        }, retry: TimeSpan.FromMilliseconds(30))
        { IdleProbeInterval = TimeSpan.FromMilliseconds(100), ProbeTimeout = TimeSpan.FromSeconds(5) };
        try
        {
            publisher.Set(AppId, Song);
            await peer.ReadyAsync(ct);
            await peer.ExpectAsync(Song.Details, ct);
            Assert.Equal(3, (await peer.ReadAsync(ct)).Opcode);

            // Pausing, stopping, and disabling all remove the same publisher snapshot.
            publisher.Set(null, null);
            using var clearDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            clearDeadline.CancelAfter(TimeSpan.FromSeconds(2));
            await peer.ExpectAsync(null, clearDeadline.Token);
            await peer.ExpectClosedAsync(ct);
            await Task.Delay(150, ct);
            Assert.Equal(1, Volatile.Read(ref attempts));
        }
        finally { await publisher.StopAsync().WaitAsync(ct); }
    }

    [Fact]
    public async Task RepeatedNonEchoingPongsCannotCauseAnIdleReconnectLoop()
    {
        using var timeout = TestTimeout(); var ct = timeout.Token;
        await using var first = new Peer();
        await using var second = new Peer();
        var attempts = 0;
        var publisher = new DiscordPresencePublisher(_ => { }, (id, token) =>
            Interlocked.Increment(ref attempts) switch
            {
                1 => first.ConnectAsync(id, token),
                2 => second.ConnectAsync(id, token),
                _ => Task.FromException<IPresenceSession>(new IOException())
            }, retry: TimeSpan.FromMilliseconds(35))
        { IdleProbeInterval = TimeSpan.FromMilliseconds(70), ProbeTimeout = TimeSpan.FromMilliseconds(220) };
        try
        {
            publisher.Set(AppId, Song);
            foreach (var peer in new[] { first, second })
            {
                await peer.ReadyAsync(ct);
                await peer.ExpectAsync(Song.Details, ct);
                Assert.Equal(3, (await peer.ReadAsync(ct)).Opcode);
                await peer.WriteAsync(4, [], ct);
            }
            // An open client that answered with incompatible probe bytes was given
            // one recovery, not a recurring cycle of reconnects and activity writes.
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
            idle.CancelAfter(TimeSpan.FromMilliseconds(550));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await second.ReadAsync(idle.Token));
            Assert.Equal(2, Volatile.Read(ref attempts));
            publisher.Set(null, null);
            await second.ExpectAsync(null, ct);
            await second.ExpectClosedAsync(ct);
        }
        finally { await publisher.StopAsync().WaitAsync(ct); }
    }

    [Fact]
    public async Task ReconnectDoesNotGetStuckOnAHungLowerNumberedPipe()
    {
        using var timeout = TestTimeout(); var ct = timeout.Token;
        await using var hung = new Peer();
        await using var healthy = new Peer();
        var seen = new List<int>();
        var connecting = DiscordPipeSession.ConnectAvailableAsync(AppId, (i, token) =>
        {
            seen.Add(i);
            return (i == 0 ? hung : healthy).OpenAsync(token);
        }, ct);
        var first = await hung.ReadAsync(ct);
        Assert.Equal(0, first.Opcode);  // Opens but does not reply READY.
        await healthy.ReadyAsync(ct);
        await using var session = await connecting.WaitAsync(ct);
        Assert.Equal(new[] { 0, 1 }, seen);
        await hung.ExpectClosedAsync(ct);
        var sending = session.SetAsync(Song, ct);
        await healthy.ExpectAsync(Song.Details, ct);
        await sending;
    }

    [Fact]
    public async Task DisablingDuringAConnectingAttemptCancelsItAndLeavesRetryDormant()
    {
        using var timeout = TestTimeout(); var ct = timeout.Token;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        var publisher = new DiscordPresencePublisher(_ => { }, async (_, token) =>
        {
            Interlocked.Increment(ref attempts);
            using var registration = token.Register(() => canceled.TrySetResult());
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new IOException();
        }, retry: TimeSpan.FromMilliseconds(30));
        try
        {
            publisher.Set(AppId, Song);
            await entered.Task.WaitAsync(ct);
            publisher.Set(null, null);
            await canceled.Task.WaitAsync(TimeSpan.FromSeconds(1), ct);
            await Task.Delay(160, ct);
            Assert.Equal(1, Volatile.Read(ref attempts));
        }
        finally { await publisher.StopAsync().WaitAsync(ct); }
    }

    [Fact]
    public async Task RateLimitedCloseUsesLocalRpcCodeAndDoesNotImmediatelyReconnect()
    {
        using var timeout = TestTimeout(); var ct = timeout.Token;
        await using var peer = new Peer();
        var reported = Channel.CreateUnbounded<string>();
        var attempts = 0;
        var publisher = new DiscordPresencePublisher(text => reported.Writer.TryWrite(text), (id, token) =>
        {
            Interlocked.Increment(ref attempts); return peer.ConnectAsync(id, token);
        }, retry: TimeSpan.FromMilliseconds(25));
        try
        {
            publisher.Set(AppId, Song);
            await peer.ReadyAsync(ct);
            await peer.ExpectAsync(Song.Details, ct);
            Assert.Equal("Activity accepted by Discord desktop.", await reported.Reader.ReadAsync(ct));
            await peer.JsonAsync(2, new { code = 4002 }, ct);
            Assert.Equal("Discord limited activity updates. Waiting to retry.", await reported.Reader.ReadAsync(ct));
            await peer.ExpectClosedAsync(ct);
            await Task.Delay(250, ct);
            Assert.Equal(1, Volatile.Read(ref attempts));
        }
        finally { await publisher.StopAsync().WaitAsync(ct); }
    }

    [Fact]
    public async Task ExplicitCommandRefusalIsNotAConnectionFailureAndAllowsAnUnpacedClear()
    {
        using var timeout = TestTimeout(); var ct = timeout.Token;
        await using var peer = new Peer();
        var reported = Channel.CreateUnbounded<string>();
        var attempts = 0;
        var publisher = new DiscordPresencePublisher(text => reported.Writer.TryWrite(text), (id, token) =>
        {
            Interlocked.Increment(ref attempts); return peer.ConnectAsync(id, token);
        }, spacing: TimeSpan.Zero);
        try
        {
            publisher.Set(AppId, Song);
            await peer.ReadyAsync(ct);
            await peer.ExpectAsync(Song.Details, ct);
            Assert.Equal("Activity accepted by Discord desktop.", await reported.Reader.ReadAsync(ct));

            var next = Song with { Details = "Updated song" };
            publisher.Set(AppId, next);
            await peer.ExpectAsync(next.Details, ct, reject: true);
            Assert.Equal("Discord rejected the activity. Waiting to retry.", await reported.Reader.ReadAsync(ct));
            Assert.Equal(1, Volatile.Read(ref attempts));

            publisher.Set(null, null);
            await peer.ExpectAsync(null, ct);
            await peer.ExpectClosedAsync(ct);
            Assert.Equal(1, Volatile.Read(ref attempts));
        }
        finally { await publisher.StopAsync().WaitAsync(ct); }
    }

    [Fact]
    public async Task WrongCommandOrNonceCannotAcknowledgeAnActivityAndCorruptFramesEndTheSession()
    {
        using var timeout = TestTimeout(); var ct = timeout.Token;
        await using var peer = new Peer();
        var opening = peer.ConnectAsync(AppId, ct);
        await peer.ReadyAsync(ct);
        await using var session = await opening;
        var pending = session.SetAsync(Song, ct);
        var activity = await peer.ReadAsync(ct);
        var nonce = activity.Json.GetProperty("nonce").GetString();

        await peer.JsonAsync(1, new { cmd = "SET_ACTIVITY", nonce = Guid.NewGuid().ToString("N") }, ct);
        await peer.JsonAsync(1, new { cmd = "DISPATCH", nonce }, ct);
        await peer.JsonAsync(1, new { cmd = "SET_ACTIVITY", evt = "READY", nonce }, ct);
        await peer.WriteAsync(3, [1], ct);
        Assert.Equal(4, (await peer.ReadAsync(ct)).Opcode); // Barrier: through the same reader after rejected ACKs.
        Assert.False(pending.IsCompleted);
        byte[] invalid = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(invalid, 1);
        BinaryPrimitives.WriteInt32LittleEndian(invalid.AsSpan(4), 65_537);
        await peer.WriteRawAsync(invalid, ct);
        await session.Ended.WaitAsync(ct);
        await Assert.ThrowsAsync<InvalidDataException>(() => pending);
    }

    [Fact]
    public async Task MalformedUtf8ReplyDoesNotTerminateThePublisherWorker()
    {
        using var timeout = TestTimeout(); var ct = timeout.Token;
        await using var corrupt = new Peer();
        await using var replacement = new Peer();
        var attempts = 0;
        var publisher = new DiscordPresencePublisher(_ => { }, (id, token) =>
            (Interlocked.Increment(ref attempts) == 1 ? corrupt : replacement).ConnectAsync(id, token),
            retry: TimeSpan.FromMilliseconds(35));
        try
        {
            publisher.Set(AppId, Song);
            await corrupt.ReadyAsync(ct);
            Assert.Equal(1, (await corrupt.ReadAsync(ct)).Opcode);
            await corrupt.WriteAsync(1, [.. "{\"cmd\":\"SET_ACTIVITY\",\"evt\":\""u8, 0xFF, .. "\"}"u8], ct);
            await replacement.ReadyAsync(ct);
            await replacement.ExpectAsync(Song.Details, ct);
            Assert.Equal(2, Volatile.Read(ref attempts));
        }
        finally { await publisher.StopAsync().WaitAsync(ct); }
    }

    private static CancellationTokenSource TestTimeout()
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        return timeout;
    }

    private sealed record Frame(int Opcode, byte[] Data)
    {
        public JsonElement Json => JsonSerializer.Deserialize<JsonElement>(Data);
    }

    private sealed class Peer : IAsyncDisposable
    {
        private readonly string _name = "dextro-rpc-reconnect-fixture-" + Guid.NewGuid().ToString("N");
        private readonly NamedPipeServerStream _server;
        internal Peer() => _server = new(_name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);

        internal async Task<Stream> OpenAsync(CancellationToken ct)
        {
            var client = new NamedPipeClientStream(".", _name, PipeDirection.InOut, PipeOptions.Asynchronous);
            try { await Task.WhenAll(_server.WaitForConnectionAsync(ct), client.ConnectAsync(ct)); return client; }
            catch { client.Dispose(); throw; }
        }
        internal async Task<IPresenceSession> ConnectAsync(string id, CancellationToken ct) =>
            await DiscordPipeSession.HandshakeAsync(await OpenAsync(ct), id, ct);

        internal async Task<Frame> ReadAsync(CancellationToken ct)
        {
            while (!_server.IsConnected) await Task.Delay(5, ct);
            var header = new byte[8];
            await _server.ReadExactlyAsync(header, ct);
            var count = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
            Assert.InRange(count, 0, 65_536);
            var data = new byte[count];
            await _server.ReadExactlyAsync(data, ct);
            return new(BinaryPrimitives.ReadInt32LittleEndian(header), data);
        }

        internal Task JsonAsync(int opcode, object message, CancellationToken ct) =>
            WriteAsync(opcode, JsonSerializer.SerializeToUtf8Bytes(message), ct);
        internal Task WriteAsync(int opcode, byte[] data, CancellationToken ct)
        {
            var bytes = new byte[8 + data.Length];
            BinaryPrimitives.WriteInt32LittleEndian(bytes, opcode);
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), data.Length);
            data.CopyTo(bytes, 8);
            return WriteRawAsync(bytes, ct);
        }
        internal async Task WriteRawAsync(byte[] bytes, CancellationToken ct)
        { await _server.WriteAsync(bytes, ct); await _server.FlushAsync(ct); }

        internal async Task ReadyAsync(CancellationToken ct)
        {
            var frame = await ReadAsync(ct);
            Assert.Equal(0, frame.Opcode);
            Assert.Equal(AppId, frame.Json.GetProperty("client_id").GetString());
            await JsonAsync(1, new { cmd = "DISPATCH", evt = "READY" }, ct);
        }

        internal async Task<JsonElement> ExpectAsync(string? title, CancellationToken ct, bool reject = false)
        {
            var frame = await ReadAsync(ct);
            // A very slow test machine can let a scheduled probe win the race with
            // a UI-equivalent state change; respond as a compatible peer would.
            while (frame.Opcode == 3)
            {
                await WriteAsync(4, frame.Data, ct);
                frame = await ReadAsync(ct);
            }
            Assert.Equal(1, frame.Opcode);
            Assert.Equal("SET_ACTIVITY", frame.Json.GetProperty("cmd").GetString());
            var activity = frame.Json.GetProperty("args").GetProperty("activity");
            if (title is null) Assert.Equal(JsonValueKind.Null, activity.ValueKind);
            else Assert.Equal(title, activity.GetProperty("details").GetString());
            var nonce = frame.Json.GetProperty("nonce").GetString();
            if (reject) await JsonAsync(1, new { cmd = "SET_ACTIVITY", evt = "ERROR", nonce }, ct);
            else await JsonAsync(1, new { cmd = "SET_ACTIVITY", nonce }, ct);
            return activity;
        }

        internal async Task ExpectClosedAsync(CancellationToken ct)
        {
            try { Assert.Equal(0, await _server.ReadAsync(new byte[1], ct)); }
            catch (IOException) { } // Windows can signal a local pipe close as broken pipe rather than EOF.
        }
        public ValueTask DisposeAsync() => _server.DisposeAsync();
    }
}
