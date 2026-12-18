using System.Buffers.Binary;
using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;

namespace Dextromethorphan.App.WindowsIntegration;

internal sealed class DiscordRejectedException() : IOException("Discord refused the activity request.");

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
    private readonly Task _reader;
    private DiscordPipeSession(Stream pipe)
    {
        _pipe = pipe;
        _reader = ReadLoopAsync();
    }

    public Task Ended => _closed.Task;

    internal static async Task<IPresenceSession> ConnectAsync(string id, CancellationToken cancellation)
    {
        for (int i = 0; i < 10; i++)
        {
            var pipe = new NamedPipeClientStream(".", "discord-ipc-" + i, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Anonymous);
            try { await pipe.ConnectAsync(45, cancellation).ConfigureAwait(false); }
            catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
            { pipe.Dispose(); continue; }
            catch { pipe.Dispose(); throw; }
            return await HandshakeAsync(pipe, id, cancellation).ConfigureAwait(false);
        }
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
            if (Ended.IsCompleted) throw new EndOfStreamException();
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
                if (opcode == 2) throw new IOException("Discord closed the connection.");
                if (opcode == 3) { await WriteAsync(4, bytes, ct).ConfigureAwait(false); continue; }
                if (opcode != 1) continue;
                using var doc = JsonDocument.Parse(bytes, new() { MaxDepth = 24 });
                var body = doc.RootElement;
                if (body.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Expected local RPC object.");
                static string? Text(JsonElement b, string key) =>
                    b.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
                var evt = Text(body, "evt"); var cmd = Text(body, "cmd"); var incoming = Text(body, "nonce");
                if (evt == "READY" && cmd == "DISPATCH") _ready.TrySetResult();
                else if (evt == "ERROR" && !_ready.Task.IsCompleted) throw new DiscordRejectedException();
                else if (!string.IsNullOrEmpty(incoming) && cmd == "SET_ACTIVITY")
                {
                    lock (_gate)
                    {
                        if (incoming != _nonce) continue;
                        if (evt == "ERROR") _pending?.TrySetException(new DiscordRejectedException());
                        else _pending?.TrySetResult();
                    }
                }
            }
        }
        catch (Exception ex) when (DiscordPresencePublisher.IsExpected(ex)) { failure = ex; }
        finally
        {
            lock (_gate)
            {
                _closed.TrySetResult();
                _pending?.TrySetException(failure ?? new EndOfStreamException());
                // Only fault an awaited handshake; normal disposal after READY never faults it.
                _ready.TrySetException(failure ?? new EndOfStreamException());
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _lifetime.Cancel();
        _pipe.Dispose();
        await _reader.ConfigureAwait(false);
        _lifetime.Dispose(); _writer.Dispose();
    }
}
