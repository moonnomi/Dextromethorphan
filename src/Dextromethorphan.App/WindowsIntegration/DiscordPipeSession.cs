using System.Buffers.Binary;
using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;

namespace Dextromethorphan.App.WindowsIntegration;

internal sealed class DiscordRejectedException() : IOException("Discord refused the activity request.");

internal sealed class DiscordPipeClosedException(int? code) : IOException("Discord closed the connection.")
{
    // Local RPC CLOSE codes, not the Discord Gateway/WebSocket error codes.
    internal bool InvalidApplication => code == 4000;
    internal bool RateLimited => code == 4002;
}

// Local Discord IPC v1, with no auth, network socket, token, SDK process or browser.
internal sealed class DiscordPipeSession : IPresenceSession
{
    private readonly Stream _pipe;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _writer = new(1, 1);
    private readonly object _gate = new();
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource? _pending;
    private string? _nonce;
    private TaskCompletionSource? _pong;
    private byte[]? _ping;
    private Exception? _failure;
    private readonly Task _reader;
    private DiscordPipeSession(Stream pipe)
    {
        _pipe = pipe;
        _reader = ReadLoopAsync();
    }

    public Task Ended => _closed.Task;
    internal Exception? Failure { get { lock (_gate) return _failure; } }

    internal static Task<IPresenceSession> ConnectAsync(string id, CancellationToken cancellation) =>
        ConnectAvailableAsync(id, OpenPipeAsync, cancellation);

    private static async Task<Stream> OpenPipeAsync(int index, CancellationToken cancellation)
    {
        var pipe = new NamedPipeClientStream(".", "discord-ipc-" + index, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Anonymous);
        try { await pipe.ConnectAsync(45, cancellation).ConfigureAwait(false); return pipe; }
        catch { pipe.Dispose(); throw; }
    }

    internal static async Task<IPresenceSession> ConnectAvailableAsync(string id,
        Func<int, CancellationToken, Task<Stream>> open, CancellationToken cancellation)
    {
        for (int i = 0; i < 10; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            Stream pipe;
            try { pipe = await open(i, cancellation).ConfigureAwait(false); }
            catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
            { continue; }
            // A registered pipe is not necessarily a ready desktop client. In particular,
            // an old instance on a lower index must not mask a healthy one on the next.
            using var handshake = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            handshake.CancelAfter(TimeSpan.FromMilliseconds(750));
            try { return await HandshakeAsync(pipe, id, handshake.Token).ConfigureAwait(false); }
            catch (Exception ex) when (!cancellation.IsCancellationRequested && DiscordPresencePublisher.IsExpected(ex)
                && ex is not (DiscordRejectedException or DiscordPipeClosedException { InvalidApplication: true }
                    or DiscordPipeClosedException { RateLimited: true }))
            { /* The failed handshake already disposed this pipe. */ }
        }
        cancellation.ThrowIfCancellationRequested();
        throw new IOException("Discord desktop is not available.");
    }

    internal static async Task<DiscordPipeSession> HandshakeAsync(Stream pipe, string id, CancellationToken ct)
    {
        var session = new DiscordPipeSession(pipe);
        try
        {
            await session.WriteAsync(0, JsonSerializer.SerializeToUtf8Bytes(new { v = 1, client_id = id }), ct).ConfigureAwait(false);
            await session._ready.Task.WaitAsync(ct).ConfigureAwait(false);
            return session;
        }
        catch { await session.DisposeAsync().ConfigureAwait(false); throw; }
    }

    public async Task SetAsync(PresenceActivity? activity, CancellationToken ct)
    {
        var nonce = Guid.NewGuid().ToString("N");
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (Ended.IsCompleted) throw _failure ?? new EndOfStreamException();
            _nonce = nonce; _pending = completion;
        }
        object? shared = null;
        if (activity is not null)
        {
            var fields = new Dictionary<string, object> { ["type"] = 2, ["details"] = activity.Details };
            if (activity.State is not null) fields["state"] = activity.State;
            if (activity.Start is not null && activity.End is not null) fields["timestamps"] = new { start = activity.Start, end = activity.End };
            if (activity.Cover is { } cover)
                fields["assets"] = new { large_image = cover.ImageUrl.AbsoluteUri };
            else if (activity.UseFallbackTile)
                fields["assets"] = new { large_image = "no_cover_found" };
            if (activity.ShowGitHubButton)
                fields["buttons"] = new[] { new { label = "View on GitHub", url = "https://github.com/moonnomi/Dextromethorphan" } };
            shared = fields;
        }
        var message = JsonSerializer.SerializeToUtf8Bytes(new { cmd = "SET_ACTIVITY", args = new { pid = Environment.ProcessId, activity = shared }, nonce });
        try
        {
            await WriteAsync(1, message, ct).ConfigureAwait(false);
            await completion.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally { lock (_gate) { _pending = null; _nonce = null; } }
    }

    // A protocol PING carries no playback data and does not consume a SET_ACTIVITY slot.
    // Require an exact echoed challenge; a delayed/unrelated PONG cannot hide a dead session.
    internal async Task PingAsync(CancellationToken ct)
    {
        var challenge = JsonSerializer.SerializeToUtf8Bytes(new { nonce = Guid.NewGuid().ToString("N") });
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (Ended.IsCompleted) throw _failure ?? new EndOfStreamException();
            _ping = challenge; _pong = completion;
        }
        try
        {
            await WriteAsync(3, challenge, ct).ConfigureAwait(false);
            await completion.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally { lock (_gate) { _ping = null; _pong = null; } }
    }

    private async Task WriteAsync(int opcode, byte[] bytes, CancellationToken ct)
    {
        var frame = new byte[8 + bytes.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(0, 4), opcode);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4, 4), bytes.Length);
        bytes.CopyTo(frame, 8);
        await _writer.WaitAsync(ct).ConfigureAwait(false);
        try { await _pipe.WriteAsync(frame, ct).ConfigureAwait(false); await _pipe.FlushAsync(ct).ConfigureAwait(false); }
        finally { _writer.Release(); }
    }

    private async Task ReadLoopAsync()
    {
        Exception? failure = null;
        var head = new byte[8];
        try
        {
            var ct = _lifetime.Token;
            while (true)
            {
                await _pipe.ReadExactlyAsync(head, ct).ConfigureAwait(false);
                var opcode = BinaryPrimitives.ReadInt32LittleEndian(head);
                var len = BinaryPrimitives.ReadInt32LittleEndian(head.AsSpan(4));
                if (len is < 0 or > 65_536) throw new InvalidDataException("Invalid local RPC frame.");
                var bytes = new byte[len];
                await _pipe.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
                if (opcode == 2) throw ReadClose(bytes);
                if (opcode == 3) { await WriteAsync(4, bytes, ct).ConfigureAwait(false); continue; }
                if (opcode == 4)
                {
                    lock (_gate) if (_ping is not null && bytes.AsSpan().SequenceEqual(_ping)) _pong?.TrySetResult();
                    continue;
                }
                if (opcode != 1) throw new InvalidDataException("Unknown local RPC opcode.");
                using var doc = JsonDocument.Parse(bytes, new() { MaxDepth = 24 });
                var body = doc.RootElement;
                if (body.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Expected local RPC object.");
                static string? Text(JsonElement b, string key)
                {
                    if (!b.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.String) return null;
                    try { return value.GetString(); }
                    catch (InvalidOperationException e) { throw new JsonException("Invalid UTF-8 in a local RPC string.", e); }
                }
                var evt = Text(body, "evt"); var cmd = Text(body, "cmd"); var incoming = Text(body, "nonce");
                if (evt == "READY" && cmd == "DISPATCH") _ready.TrySetResult();
                else if (evt == "ERROR" && !_ready.Task.IsCompleted) throw new DiscordRejectedException();
                else if (!string.IsNullOrEmpty(incoming) && cmd == "SET_ACTIVITY")
                {
                    lock (_gate)
                    {
                        if (incoming != _nonce) continue;
                        if (evt == "ERROR") _pending?.TrySetException(new DiscordRejectedException());
                        else if (!body.TryGetProperty("evt", out var eventValue) || eventValue.ValueKind == JsonValueKind.Null)
                            _pending?.TrySetResult();
                    }
                }
            }
        }
        catch (Exception ex) when (DiscordPresencePublisher.IsExpected(ex)) { failure = ex; }
        finally
        {
            lock (_gate)
            {
                _failure = failure ?? new EndOfStreamException();
                _closed.TrySetResult();
                _pending?.TrySetException(_failure);
                _pong?.TrySetException(_failure);
                // Only fault an awaited handshake; normal disposal after READY never faults it.
                _ready.TrySetException(_failure);
            }
        }
    }

    private static DiscordPipeClosedException ReadClose(byte[] bytes)
    {
        try
        {
            using var doc = JsonDocument.Parse(bytes, new() { MaxDepth = 12 });
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("code", out var code)
                && code.ValueKind == JsonValueKind.Number && code.TryGetInt32(out var number))
                return new DiscordPipeClosedException(number);
        }
        catch (JsonException) { /* Some clients close with an empty body. */ }
        return new DiscordPipeClosedException(null);
    }

    public async ValueTask DisposeAsync()
    {
        _lifetime.Cancel();
        _pipe.Dispose();
        await _reader.ConfigureAwait(false);
        _lifetime.Dispose(); _writer.Dispose();
    }
}
