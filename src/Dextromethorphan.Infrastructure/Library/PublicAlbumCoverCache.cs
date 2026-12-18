using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dextromethorphan.Infrastructure.Storage;

namespace Dextromethorphan.Infrastructure.Library;

/// <summary>Per-profile cache for confirmed public-cover results. Callers serialize access and open it lazily.</summary>
internal sealed class PublicAlbumCoverCache(AppPaths? paths, TimeProvider clock)
{
    internal const int PositiveLimit = 1_024;
    internal const int MissLimit = 512;
    private const int FileByteLimit = 384 * 1024;
    private const long MissSeconds = 7 * 24 * 60 * 60;
    private readonly Dictionary<string, PublicAlbumCover> _positive = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();
    private readonly Dictionary<string, long> _confirmedMisses = new(StringComparer.Ordinal);
    private bool _loaded;

    internal static string KeyFor(PublicAlbumKey key)
    {
        // Tags cannot contain NUL, so the separator cannot collide with a tag boundary.
        var normalized = key.Artist.ToUpperInvariant() + "\0" + key.Album.ToUpperInvariant();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
    }

    internal async Task<(bool Hit, PublicAlbumCover? Cover)> ReadAsync(string key, CancellationToken cancellation)
    {
        if (!_loaded)
        {
            if (paths is not null) await LoadAsync(paths.DiscordCoverCacheFile, cancellation).ConfigureAwait(false);
            _loaded = true;
        }
        if (_positive.TryGetValue(key, out var cover)) return (true, cover);
        if (_confirmedMisses.TryGetValue(key, out var expires) && expires > clock.GetUtcNow().ToUnixTimeSeconds())
            return (true, null);
        _confirmedMisses.Remove(key);
        return (false, null);
    }

    // A null cover is valid here only for a definitive catalog miss, never a network or parser failure.
    internal async Task RememberAsync(string key, PublicAlbumCover? cover, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        if (cover is not null) AddPositive(key, cover);
        else AddMiss(key, now + MissSeconds);
        if (paths is null) return;

        var path = paths.DiscordCoverCacheFile;
        var temporary = path + ".tmp"; // The player has one instance per data root.
        try
        {
            Directory.CreateDirectory(paths.Root);
            var entries = new Dictionary<string, object>(_positive.Count + _confirmedMisses.Count, StringComparer.Ordinal);
            foreach (var hash in _order) entries.Add(hash, _positive[hash].ImageUrl.AbsoluteUri);
            foreach (var (hash, expires) in _confirmedMisses)
                if (expires > now) entries.Add(hash, expires);

            // Keep the last complete file through an interrupted or failed save.
            await using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 4096, useAsync: true))
                await JsonSerializer.SerializeAsync(stream, entries, cancellationToken: cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* In-memory hit still works. */ }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private async Task LoadAsync(string path, CancellationToken cancellation)
    {
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
            if (stream.Length > FileByteLimit) return;
            using var json = await JsonDocument.ParseAsync(stream, new() { MaxDepth = 4 }, cancellation).ConfigureAwait(false);
            if (json.RootElement.ValueKind != JsonValueKind.Object) return;
            var now = clock.GetUtcNow().ToUnixTimeSeconds();
            foreach (var entry in json.RootElement.EnumerateObject())
            {
                string key;
                try { key = entry.Name; }
                catch (InvalidOperationException) { continue; } // Lazy UTF-8 decoding; skip only this broken entry.
                if (key.Length != 64 || !key.All(IsUpperHex)) continue;
                if (entry.Value.ValueKind == JsonValueKind.Number)
                {
                    if (entry.Value.TryGetInt64(out var expires) && expires > now && expires <= now + MissSeconds)
                        AddMiss(key, expires);
                    continue;
                }
                if (entry.Value.ValueKind != JsonValueKind.String) continue;
                string? text;
                try { text = entry.Value.GetString(); }
                catch (InvalidOperationException) { continue; }
                if (text is { Length: <= 200 } && Uri.TryCreate(text, UriKind.Absolute, out var uri)
                    && PublicAlbumCover.FromArchiveRedirect(uri) is { } cover)
                    AddPositive(key, cover);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { /* Cold lookup on bad data. */ }
    }

    private void AddPositive(string key, PublicAlbumCover cover)
    {
        _confirmedMisses.Remove(key);
        if (!_positive.TryAdd(key, cover)) return;
        _order.Enqueue(key);
        if (_order.Count > PositiveLimit) _positive.Remove(_order.Dequeue());
    }

    private void AddMiss(string key, long expires)
    {
        if (_positive.ContainsKey(key)) return;
        _confirmedMisses[key] = expires;
        if (_confirmedMisses.Count > MissLimit)
            _confirmedMisses.Remove(_confirmedMisses.MinBy(entry => entry.Value).Key);
    }

    private static bool IsUpperHex(char c) => char.IsAsciiDigit(c) || c is >= 'A' and <= 'F';
}
