using System.Security.Cryptography;
using System.Text;
using Dextromethorphan.Core.Abstractions;
using Dextromethorphan.Infrastructure.Storage;

namespace Dextromethorphan.Infrastructure.Library;

public sealed class ArtworkCache(AppPaths paths, ISettingsService settings) : IArtworkCache
{
    private static readonly string[] StoredExtensions =
        [".jpg", ".png", ".gif", ".bmp", ".tiff", ".webp", ".art"];
    private readonly SemaphoreSlim _gate = new(1, 1);
    private DateTimeOffset _nextPrune = DateTimeOffset.MinValue;
    private long _lastCheck;
    private (DateTime Root, DateTime Thumbnails, long Limit) _checkedCache;

    public bool IsManagedPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            var root = Path.GetFullPath(paths.ArtworkCache)
                           .TrimEnd(
                               Path.DirectorySeparatorChar,
                               Path.AltDirectorySeparatorChar)
                       + Path.DirectorySeparatorChar;
            return Path.GetFullPath(path).StartsWith(
                root,
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (
            exception is ArgumentException
                or NotSupportedException
                or PathTooLongException)
        {
            return false;
        }
    }

    public async Task<string?> StoreAsync(string mediaPath, DateTimeOffset modifiedAt, ReadOnlyMemory<byte> artwork, CancellationToken cancellationToken = default)
    {
        if (artwork.IsEmpty) return null;
        if (!ArtworkImageInspector.TryInspect(artwork.Span, out var image, out _)) return null;
        paths.EnsureCreated();
        var target = CachePath(mediaPath, modifiedAt, artwork.Span, image.Extension);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (!File.Exists(target))
            {
                var temporary = target + ".tmp";
                await using (var stream = new FileStream(
                                 temporary,
                                 FileMode.Create,
                                 FileAccess.Write,
                                 FileShare.None,
                                 32 * 1024,
                                 true))
                {
                    await stream.WriteAsync(artwork, cancellationToken);
                    await stream.FlushAsync(cancellationToken);
                    stream.Flush(flushToDisk: true);
                }
                File.Move(temporary, target, true);
                _lastCheck = 0;
            }
            File.SetLastWriteTimeUtc(target, DateTime.UtcNow);
        }
        finally { _gate.Release(); }
        if (DateTimeOffset.UtcNow >= _nextPrune)
        {
            _nextPrune = DateTimeOffset.UtcNow.AddMinutes(1);
            await PruneAsync(cancellationToken);
        }
        return target;
    }

    public async Task<string?> GetOrCreateAsync(string mediaPath, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(mediaPath)) return null;
        var external = await Task.Run(
            () => ExternalArtworkResolver.FindPreferredForMedia(mediaPath, cancellationToken),
            cancellationToken);
        if (external is not null) return external;
        var modifiedAt = new DateTimeOffset(File.GetLastWriteTimeUtc(mediaPath), TimeSpan.Zero);
        var existing = FindExistingCachePath(mediaPath, modifiedAt);
        if (existing is not null)
        {
            try { File.SetLastWriteTimeUtc(existing, DateTime.UtcNow); } catch (IOException) { }
            return existing;
        }
        return await Task.Run(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var file = TagLib.File.Create(mediaPath);
                var bytes = file.Tag.Pictures.FirstOrDefault()?.Data.Data;
                return bytes is { Length: > 0 } ? await StoreAsync(mediaPath, modifiedAt, bytes, cancellationToken) : null;
            }
            catch (Exception exception) when (exception is not OperationCanceledException) { return null; }
        }, cancellationToken);
    }

    public Task PruneAsync(CancellationToken cancellationToken = default) =>
        PruneAsync(force: true, cancellationToken);

    public Task PruneIfNeededAsync(CancellationToken cancellationToken = default) =>
        PruneAsync(force: false, cancellationToken);

    private async Task PruneAsync(bool force, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // WaitAsync can complete synchronously on the WPF dispatcher.
            await Task.Run(() => PruneFiles(force, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    private void PruneFiles(bool force, CancellationToken cancellationToken)
    {
        var limit = settings.Current.ArtworkCacheMegabytes * 1024L * 1024L;
        var stamp = (Directory.GetLastWriteTimeUtc(paths.ArtworkCache),
            Directory.GetLastWriteTimeUtc(Path.Combine(paths.ArtworkCache, "thumbnails")), limit);
        // Reconcile periodically even when a nested directory changed without
        // touching its parent. Explicit prune requests always run immediately.
        if (!force && _lastCheck != 0 && stamp == _checkedCache &&
            Environment.TickCount64 - _lastCheck < 600_000) return;

        paths.EnsureCreated();
        _lastCheck = 0;
        var files = new List<FileInfo>();
        long total = 0;
        var expired = DateTime.UtcNow.AddHours(-1);
        foreach (var file in new DirectoryInfo(paths.ArtworkCache).EnumerateFiles("*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (file.Extension.Equals(".tmp", StringComparison.OrdinalIgnoreCase))
            {
                if (file.LastWriteTimeUtc < expired)
                    try { file.Delete(); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                continue;
            }
            total += file.Length;
            files.Add(file);
        }

        if (total <= limit)
        {
            _checkedCache = stamp;
            _lastCheck = Environment.TickCount64;
            return;
        }

        files.Sort(static (a, b) =>
        {
            var order = b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc);
            return order != 0 ? order : StringComparer.OrdinalIgnoreCase.Compare(a.FullName, b.FullName);
        });
        long retained = 0;
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            retained += file.Length;
            if (retained <= limit) continue;
            try { file.Delete(); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    public async Task<ArtworkCacheStats> GetStatsAsync(CancellationToken cancellationToken = default)
    {
        paths.EnsureCreated();
        await _gate.WaitAsync(cancellationToken);
        try
        {
            long bytes = 0;
            var originals = 0;
            var thumbnails = 0;
            var temporary = 0;
            foreach (var file in new DirectoryInfo(paths.ArtworkCache).EnumerateFiles("*", SearchOption.AllDirectories))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (file.Extension.Equals(".tmp", StringComparison.OrdinalIgnoreCase))
                {
                    temporary++;
                    continue;
                }
                bytes += file.Length;
                if (file.DirectoryName?.Equals(Path.Combine(paths.ArtworkCache, "thumbnails"), StringComparison.OrdinalIgnoreCase) == true)
                    thumbnails++;
                else
                    originals++;
            }
            return new ArtworkCacheStats(bytes, originals, thumbnails, temporary);
        }
        finally { _gate.Release(); }
    }

    public async Task ClearAsync(CancellationToken cancellationToken = default)
    {
        paths.EnsureCreated();
        await _gate.WaitAsync(cancellationToken);
        try
        {
            foreach (var file in new DirectoryInfo(paths.ArtworkCache).EnumerateFiles("*", SearchOption.AllDirectories))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try { file.Delete(); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            _lastCheck = 0;
            _nextPrune = DateTimeOffset.MinValue;
        }
        finally { _gate.Release(); }
    }

    private string? FindExistingCachePath(string mediaPath, DateTimeOffset modifiedAt)
    {
        var prefix = CachePathPrefix(mediaPath, modifiedAt);
        var legacy = StoredExtensions
            .Select(extension => prefix + extension)
            .FirstOrDefault(File.Exists);
        if (legacy is not null) return legacy;
        return new DirectoryInfo(paths.ArtworkCache)
            .EnumerateFiles(Path.GetFileName(prefix) + "-*", SearchOption.TopDirectoryOnly)
            .Where(file => StoredExtensions.Contains(file.Extension, StringComparer.OrdinalIgnoreCase))
            .OrderByDescending(file => file.LastWriteTimeUtc)
            .ThenBy(file => file.FullName, StringComparer.OrdinalIgnoreCase)
            .Select(file => file.FullName)
            .FirstOrDefault();
    }

    private string CachePath(
        string mediaPath,
        DateTimeOffset modifiedAt,
        ReadOnlySpan<byte> artwork,
        string extension)
    {
        var contentHash = Convert.ToHexString(SHA256.HashData(artwork)).ToLowerInvariant();
        return $"{CachePathPrefix(mediaPath, modifiedAt)}-{contentHash}{extension}";
    }

    private string CachePathPrefix(string mediaPath, DateTimeOffset modifiedAt)
    {
        var identity = $"{Path.GetFullPath(mediaPath).ToUpperInvariant()}|{modifiedAt.UtcTicks}";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))).ToLowerInvariant();
        return Path.Combine(paths.ArtworkCache, hash);
    }
}
